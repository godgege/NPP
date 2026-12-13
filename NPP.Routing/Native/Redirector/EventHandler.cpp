#include "EventHandler.h"

#include "DNSHandler.h"
#include "TCPHandler.h"
#include "ProcessRules.h"

extern bool filterParent;
extern bool filterTCP;
extern bool filterUDP;
extern bool filterDNS;

extern bool dnsOnly;

extern vector<wstring> bypassList;
extern vector<wstring> handleList;

DWORD CurrentID = 0;
atomic<shared_ptr<const ProcessRules>> compiledHandleRules;

namespace
{
	constexpr size_t MaxProcessTreeDepth = 32;
	atomic_bool callbackShutdown = true;
	atomic_uint callbackCount = 0;
	shared_ptr<const ProcessRules> pendingPathRules;
	mutex ruleUpdateLock;

	CompiledRule CompileRule(const wchar_t* pattern)
	{
		return { {}, {}, wregex(pattern, regex_constants::ECMAScript | regex_constants::icase) };
	}

	void LeaveCallback()
	{
		if (callbackCount.fetch_sub(1, memory_order_acq_rel) == 1)
			callbackCount.notify_all();
	}

	class CallbackGuard
	{
	public:
		CallbackGuard()
		{
			if (callbackShutdown.load(memory_order_acquire))
				return;

			callbackCount.fetch_add(1, memory_order_acq_rel);
			if (callbackShutdown.load(memory_order_acquire))
			{
				LeaveCallback();
				return;
			}

			entered = true;
		}

		~CallbackGuard()
		{
			if (entered)
				LeaveCallback();
		}

		explicit operator bool() const
		{
			return entered;
		}

	private:
		bool entered = false;
	};

	struct UDPContext
	{
		UDPContext(ENDPOINT_ID id, DWORD processId, wstring processName, DownloadCounter downloads) :
			id(id), processId(processId), processName(move(processName)), downloads(move(downloads))
		{
		}

		~UDPContext();
		bool Send(PSOCKADDR_IN6 target, const char* buffer, int length, PNF_UDP_OPTIONS options);
		void Stop();
		void ObserveDns(const SOCKADDR_IN6& target, const char* buffer, int length) const noexcept;
		const DownloadCounter& Downloads() const noexcept { return downloads; }

	private:
		void Receive();

		ENDPOINT_ID id;
		DWORD processId;
		wstring processName;
		DownloadCounter downloads;
		optional<SOCKADDR_IN6> lastLoggedTarget;
		mutex operationLock;
		atomic_bool stopping = false;
		SocksHelper::UDP remote;
		thread receiveThread;
		vector<unsigned char> option;
	};
}

mutex udpContextLock;
map<ENDPOINT_ID, shared_ptr<UDPContext>> udpContext;

atomic_ullong UP = { 0 };
atomic_ullong DL = { 0 };
atomic_ullong UNMATCHED_TCP = { 0 };
atomic_ullong UNMATCHED_UDP = { 0 };

UDPContext::~UDPContext()
{
	Stop();
}

bool UDPContext::Send(PSOCKADDR_IN6 target, const char* buffer, int length, PNF_UDP_OPTIONS options)
{
	lock_guard<mutex> lock(operationLock);
	if (stopping.load(memory_order_acquire) || target == nullptr || buffer == nullptr ||
		options == nullptr || options->optionsLength < 0)
		return false;

	if (!remote.IsAssociated() && !remote.Associate())
		return false;
	if (!remote.IsReady() && !remote.CreateUDP())
		return false;
	if (remote.Send(target, buffer, length) != length)
		return false;

	// Establish the outbound flow before polling for its replies.
	if (!receiveThread.joinable())
	{
		try
		{
			auto optionSize = sizeof(NF_UDP_OPTIONS) +
				(options->optionsLength > 0 ? static_cast<size_t>(options->optionsLength) - 1 : 0);
			option.resize(optionSize);
			memcpy(option.data(), options, optionSize);
			receiveThread = thread([this] { Receive(); });
		}
		catch (...)
		{
			remote.Stop();
			return false;
		}
	}

	const auto targetLength = target->sin6_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
	if (!lastLoggedTarget || memcmp(&*lastLoggedTarget, target, targetLength) != 0)
	{
		lastLoggedTarget = *target;
		WriteTrafficObservation("udpAccess", id, processId, processName, *target, "UDP", {});
	}
	return true;
}

void UDPContext::ObserveDns(const SOCKADDR_IN6& target, const char* buffer, int length) const noexcept
{
	if (buffer == nullptr || length <= 0) return;
	try
	{
		const auto name = ReadDnsQuestion(string_view(buffer, static_cast<size_t>(length)));
		if (!name.empty())
			WriteTrafficObservation("dnsQuery", id, processId, processName, target, "DNS", name);
	}
	catch (...) { /* Diagnostics must not interfere with forwarding. */ }
}

void UDPContext::Stop()
{
	stopping.store(true, memory_order_release);
	thread worker;
	{
		lock_guard<mutex> lock(operationLock);
		remote.Stop();
		if (receiveThread.joinable())
			worker = move(receiveThread);
	}

	if (worker.joinable())
		worker.join();
}

void UDPContext::Receive()
{
	vector<char> buffer(65536);
	while (!stopping.load(memory_order_acquire))
	{
		SOCKADDR_IN6 target{};
		int length = remote.Read(&target, buffer.data(), static_cast<int>(buffer.size()), nullptr);
		if (length == 0)
			continue;
		if (length == SOCKET_ERROR)
			break;
		if (stopping.load(memory_order_acquire))
			break;

		DL += length;
		if (nf_udpPostReceive(id, reinterpret_cast<unsigned char*>(&target), buffer.data(), length,
			reinterpret_cast<PNF_UDP_OPTIONS>(option.data())) == NF_STATUS_SUCCESS)
			downloads->fetch_add(length, memory_order_relaxed);
	}

	remote.Stop();
}

wstring ConvertIP(PSOCKADDR addr)
{
	WCHAR buffer[MAX_PATH] = L"";
	DWORD bufferLength = MAX_PATH;

	if (addr->sa_family == AF_INET)
	{
		WSAAddressToStringW(addr, sizeof(SOCKADDR_IN), NULL, buffer, &bufferLength);
	}
	else
	{
		WSAAddressToStringW(addr, sizeof(SOCKADDR_IN6), NULL, buffer, &bufferLength);
	}

	return buffer;
}

wstring GetProcessName(DWORD id)
{
	if (id == 0)
	{
		return L"Idle";
	}

	if (id == 4)
	{
		return L"System";
	}

	wstring image;
	FILETIME created{};
	if (TryGetProcessIdentity(id, image, created)) return image;
	wchar_t name[MAX_PATH]{};
	if (!nf_getProcessNameFromKernel(id, name, MAX_PATH))
	{
		if (!nf_getProcessNameW(id, name, MAX_PATH))
		{
			return L"Unknown";
		}
	}

	wchar_t data[MAX_PATH];
	auto length = GetLongPathNameW(name, data, MAX_PATH);
	if (length && length < MAX_PATH)
	{
		return data;
	}

	return name;
}

bool checkBypassName(const wstring& name)
{
	for (size_t i = 0; i < bypassList.size(); i++)
	{
		if (regex_search(name, wregex(bypassList[i])))
		{
			return true;
		}
	}

	return false;
}

bool eh_set_path_rules(const wchar_t* const* paths, const wchar_t* const* owners, size_t count, bool live)
{
	CallbackGuard guard;
	if (live != static_cast<bool>(guard) || (count && (!paths || !owners))) return false;
	try
	{
		lock_guard lock(ruleUpdateLock);
		auto current = compiledHandleRules.load();
		auto updated = make_shared<ProcessRules>();
		updated->reserve(count);
		for (size_t i = 0; i < count; ++i)
		{
			if (!paths[i] || !owners[i]) return false;
			CompiledRule rule{ paths[i], owners[i], nullopt };
			if (rule.path.size() < 3 || (!rule.Directory() &&
				(rule.path.size() < 5 || !EqualPath(wstring_view(rule.path).substr(rule.path.size() - 4), L".exe"))))
				return false;
			if (live && current)
			{
				for (const auto& previous : *current)
				{
					if (EqualPath(previous.path, rule.path) && EqualPath(previous.owner, rule.owner))
					{
						rule.downloads = previous.downloads;
						break;
					}
				}
			}
			updated->push_back(move(rule));
		}
		if (live) compiledHandleRules.store(move(updated));
		else pendingPathRules = move(updated);
		return true;
	}
	catch (const exception&) { return false; }
}

size_t eh_read_downloads(ULONG64* values, size_t capacity)
{
	CallbackGuard guard;
	if (!guard || values == nullptr) return 0;
	const auto rules = compiledHandleRules.load();
	if (!rules || capacity < rules->size()) return 0;
	for (size_t i = 0; i < rules->size(); ++i)
		values[i] = (*rules)[i].downloads->load(memory_order_relaxed);
	return rules->size();
}

bool eh_append_rules(const wchar_t* const* patterns, size_t count)
{
	CallbackGuard guard;
	if (!guard || patterns == nullptr || count == 0) return false;
	try
	{
		lock_guard<mutex> lock(ruleUpdateLock);
		const auto current = compiledHandleRules.load();
		if (!current || count > current->max_size() - current->size()) return false;

		auto updated = make_shared<vector<CompiledRule>>();
		updated->reserve(current->size() + count);
		updated->insert(updated->end(), current->begin(), current->end());
		for (size_t i = 0; i < count; ++i)
		{
			if (patterns[i] == nullptr || patterns[i][0] == L'\0') return false;
			updated->push_back(CompileRule(patterns[i]));
		}

		// Existing rules keep their counters, including those held by open connections.
		compiledHandleRules.store(move(updated));
		return true;
	}
	catch (const exception&)
	{
		return false;
	}
}

bool eh_remove_rules(const size_t* indexes, size_t count)
{
	CallbackGuard guard;
	if (!guard || indexes == nullptr || count == 0) return false;
	try
	{
		lock_guard<mutex> lock(ruleUpdateLock);
		const auto current = compiledHandleRules.load();
		if (!current || count > current->size()) return false;

		for (size_t i = 0; i < count; ++i)
		{
			if (indexes[i] >= current->size() || (i > 0 && indexes[i] <= indexes[i - 1]))
				return false;
		}

		auto updated = make_shared<vector<CompiledRule>>();
		updated->reserve(current->size() - count);
		size_t removal = 0;
		for (size_t i = 0; i < current->size(); ++i)
		{
			if (removal < count && indexes[removal] == i)
				++removal;
			else
				updated->push_back((*current)[i]);
		}

		compiledHandleRules.store(move(updated));
		return true;
	}
	catch (const exception&)
	{
		return false;
	}
}

DownloadCounter findHandleRule(DWORD id, const wstring& name, const wchar_t*& source)
{
	const auto rules = compiledHandleRules.load();
	if (!rules || rules->empty()) return {};
	if (auto rule = MatchProcess(*rules, name))
	{
		source = rule->Directory() ? L"directory" : L"exact";
		return rule->downloads;
	}

	if (!filterParent)
		return {};

	source = L"inherited";
	wstring currentName;
	FILETIME currentCreationTime{};
	if (!TryGetProcessIdentity(id, currentName, currentCreationTime)) return {};
	auto created = CreationKey(currentCreationTime);
	if (auto inherited = processOwnership.Inherited(id, created, *rules)) return inherited;

	PROCESSENTRY32W PE;
	memset(&PE, 0, sizeof(PROCESSENTRY32W));
	PE.dwSize = sizeof(PROCESSENTRY32W);

	auto hSnapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
	if (hSnapshot == INVALID_HANDLE_VALUE)
		return {};

	if (!Process32FirstW(hSnapshot, &PE))
	{
		CloseHandle(hSnapshot);
		return {};
	}

	map<DWORD, DWORD> parentByProcessId;
	do
	{
		parentByProcessId[PE.th32ProcessID] = PE.th32ParentProcessID;
	} while (Process32NextW(hSnapshot, &PE));
	CloseHandle(hSnapshot);

	set<DWORD> visitedProcessIds{ id };
	auto currentId = id;
	for (size_t depth = 0; depth < MaxProcessTreeDepth; depth++)
	{
		auto parentEntry = parentByProcessId.find(currentId);
		if (parentEntry == parentByProcessId.end())
			break;

		auto parentId = parentEntry->second;
		if (parentId == 0 || !visitedProcessIds.insert(parentId).second)
			break;

		wstring parentName;
		FILETIME parentCreationTime{};
		if (!TryGetProcessIdentity(parentId, parentName, parentCreationTime) ||
			CompareFileTime(&parentCreationTime, &currentCreationTime) > 0)
			break;

		const auto* rule = MatchProcess(*rules, parentName);
		auto token = rule ? rule->downloads : processOwnership.Inherited(parentId, CreationKey(parentCreationTime), *rules);
		if (token)
		{
			processOwnership.Remember(id, created, token);
			return token;
		}

		currentId = parentId;
		currentCreationTime = parentCreationTime;
	}

	return {};
}

bool eh_init()
{
	callbackShutdown.store(true, memory_order_release);
	CurrentID = GetCurrentProcessId();
	UNMATCHED_TCP = 0;
	UNMATCHED_UDP = 0;
	try
	{
		auto rules = make_shared<ProcessRules>();
		if (pendingPathRules) *rules = *pendingPathRules;
		rules->reserve(rules->size() + handleList.size());
		for (const auto& rule : handleList)
			rules->push_back(CompileRule(rule.c_str()));
		compiledHandleRules.store(move(rules));
	}
	catch (const exception&)
	{
		return false;
	}

	if (!DNSHandler::INIT())
	{
		compiledHandleRules.store(nullptr);
		return false;
	}

	if (!TCPHandler::INIT())
	{
		DNSHandler::FREE();
		compiledHandleRules.store(nullptr);
		return false;
	}

	if (filterParent) StartProcessTracking();
	callbackShutdown.store(false, memory_order_release);
	return true;
}

void eh_begin_shutdown()
{
	callbackShutdown.store(true, memory_order_release);
}

void eh_free()
{
	auto active = callbackCount.load(memory_order_acquire);
	while (active != 0)
	{
		callbackCount.wait(active, memory_order_acquire);
		active = callbackCount.load(memory_order_acquire);
	}

	vector<shared_ptr<UDPContext>> contexts;
	{
		lock_guard<mutex> lock(udpContextLock);
		contexts.reserve(udpContext.size());
		for (auto& context : udpContext)
			contexts.emplace_back(move(context.second));
		udpContext.clear();
	}

	for (const auto& context : contexts)
		context->Stop();

	DNSHandler::FREE();
	TCPHandler::FREE();
	if (filterParent) StopProcessTracking();
	compiledHandleRules.store(nullptr);

	UP = 0;
	DL = 0;
}

void threadStart()
{

}

void threadEnd()
{

}

void tcpConnectRequest(ENDPOINT_ID id, PNF_TCP_CONN_INFO info)
{
	CallbackGuard guard;
	if (!guard)
		return;

	if (CurrentID == info->processId)
	{
		nf_tcpDisableFiltering(id);
		return;
	}

	if (!filterTCP)
	{
		nf_tcpDisableFiltering(id);

		wcout << "[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][!filterTCP] " << GetProcessName(info->processId) << endl;
		return;
	}

	const auto processName = GetProcessName(info->processId);
	if (checkBypassName(processName))
	{
		nf_tcpDisableFiltering(id);

		wcout << "[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][checkBypassName] " << processName << endl;
		return;
	}

	const wchar_t* source = nullptr;
	auto downloads = findHandleRule(info->processId, processName, source);
	if (!downloads)
	{
		nf_tcpDisableFiltering(id);

		// Log only logarithmic samples (1, 2, 4, 8, ...) so unrelated
		// applications remain diagnosable without writing one line per flow.
		auto unmatchedCount = ++UNMATCHED_TCP;
		if ((unmatchedCount & (unmatchedCount - 1)) == 0)
			wcout << "[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][!checkHandleName][sample " << unmatchedCount << "] " << processName << endl;
		return;
	}

	if (info->ip_family != AF_INET && info->ip_family != AF_INET6)
	{
		nf_tcpDisableFiltering(id);

		wcout << "[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][!IPv4 && !IPv6] " << GetProcessName(info->processId) << endl;
		return;
	}

	SOCKADDR_IN6 client;
	memcpy(&client, info->localAddress, sizeof(SOCKADDR_IN6));

	SOCKADDR_IN6 remote;
	memcpy(&remote, info->remoteAddress, sizeof(SOCKADDR_IN6));

	const auto port = TCPHandler::CreateHandler(id, info->processId, client, remote, processName, move(downloads));
	if (!port)
	{
		info->filteringFlag |= NF_BLOCK;
		return;
	}
	if (info->ip_family == AF_INET)
	{
		auto addr = (PSOCKADDR_IN)info->remoteAddress;
		addr->sin_family = AF_INET;
		addr->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		addr->sin_port = port;
	}

	if (info->ip_family == AF_INET6)
	{
		auto addr = (PSOCKADDR_IN6)info->remoteAddress;
		IN6ADDR_SETLOOPBACK(addr);
		addr->sin6_port = port;
	}

	// Connect indication alone does not report tcpClosed for redirected sockets.
	info->filteringFlag |= NF_FILTER;
	WriteRuleMatch(id, info->processId, processName, source, ConvertIP((PSOCKADDR)&remote));
}

void tcpConnected(ENDPOINT_ID id, PNF_TCP_CONN_INFO info)
{
	UNREFERENCED_PARAMETER(id);
	UNREFERENCED_PARAMETER(info);
}

void tcpCanSend(ENDPOINT_ID id)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UNREFERENCED_PARAMETER(id);
}

void tcpSend(ENDPOINT_ID id, const char* buffer, int length)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UP += length;

	nf_tcpPostSend(id, buffer, length);
}

void tcpCanReceive(ENDPOINT_ID id)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UNREFERENCED_PARAMETER(id);
}

void tcpReceive(ENDPOINT_ID id, const char* buffer, int length)
{
	CallbackGuard guard;
	if (!guard)
		return;

	DL += length;

	nf_tcpPostReceive(id, buffer, length);
}

void tcpClosed(ENDPOINT_ID id, PNF_TCP_CONN_INFO info)
{
	CallbackGuard guard;
	if (!guard)
		return;

	SOCKADDR_IN6 client;
	memcpy(&client, info->localAddress, sizeof(SOCKADDR_IN6));

	TCPHandler::DeleteHandler(id, client);
}

void udpCreated(ENDPOINT_ID id, PNF_UDP_CONN_INFO info)
{
	CallbackGuard guard;
	if (!guard)
		return;

	if (CurrentID == info->processId)
	{
		nf_udpDisableFiltering(id);
		return;
	}

	if (!filterUDP)
	{
		if (!filterDNS) nf_udpDisableFiltering(id);

		wcout << "[Redirector][EventHandler][udpCreated][" << id << "][" << info->processId << "][!filterUDP] " << GetProcessName(info->processId) << endl;
		return;
	}

	auto processName = GetProcessName(info->processId);
	if (checkBypassName(processName))
	{
		if (dnsOnly) nf_udpDisableFiltering(id);

		wcout << "[Redirector][EventHandler][udpCreated][" << id << "][" << info->processId << "][checkBypassName] " << processName << endl;
		return;
	}

	const wchar_t* source = nullptr;
	auto downloads = findHandleRule(info->processId, processName, source);
	if (!downloads)
	{
		if (dnsOnly) nf_udpDisableFiltering(id);

		auto unmatchedCount = ++UNMATCHED_UDP;
		if ((unmatchedCount & (unmatchedCount - 1)) == 0)
			wcout << "[Redirector][EventHandler][udpCreated][" << id << "][" << info->processId << "][!checkHandleName][sample " << unmatchedCount << "] " << processName << endl;
		return;
	}

	WriteRuleMatch(id, info->processId, processName, source);

	DNSHandler::Activate(id);
	auto context = make_shared<UDPContext>(id, info->processId, move(processName), move(downloads));
	shared_ptr<UDPContext> oldContext;
	{
		lock_guard<mutex> lock(udpContextLock);
		auto existing = udpContext.find(id);
		if (existing != udpContext.end())
		{
			oldContext = move(existing->second);
			existing->second = move(context);
		}
		else
		{
			udpContext.emplace(id, move(context));
		}
	}

	if (oldContext)
		oldContext->Stop();
}

void udpConnectRequest(ENDPOINT_ID id, PNF_UDP_CONN_REQUEST info)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UNREFERENCED_PARAMETER(id);
	UNREFERENCED_PARAMETER(info);
}

void udpCanSend(ENDPOINT_ID id)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UNREFERENCED_PARAMETER(id);
}

void udpSend(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options)
{
	CallbackGuard guard;
	if (!guard)
		return;

	shared_ptr<UDPContext> context;
	{
		lock_guard<mutex> lock(udpContextLock);
		auto found = udpContext.find(id);
		if (found != udpContext.end())
			context = found->second;
	}

	if (DNSHandler::IsDNS((PSOCKADDR_IN6)target))
	{
		if (!filterDNS)
		{
			nf_udpPostSend(id, target, buffer, length, options);

			wcout << "[Redirector][EventHandler][udpSend][" << id << "] B DNS to " << ConvertIP((PSOCKADDR)target) << endl;
			return;
		}
		else
		{
			UP += length;
			if (context)
				context->ObserveDns(*reinterpret_cast<const SOCKADDR_IN6*>(target), buffer, length);
			DNSHandler::CreateHandler(id, (PSOCKADDR_IN6)target, buffer, length, options,
				context ? context->Downloads() : nullptr);
			return;
		}
	}

	if (!context)
	{
		nf_udpPostSend(id, target, buffer, length, options);
		return;
	}

	if (context->Send((PSOCKADDR_IN6)target, buffer, length, options))
		UP += length;
}

void udpCanReceive(ENDPOINT_ID id)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UNREFERENCED_PARAMETER(id);
}

void udpReceive(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options)
{
	CallbackGuard guard;
	if (!guard)
		return;

	nf_udpPostReceive(id, target, buffer, length, options);
}

void udpClosed(ENDPOINT_ID id, PNF_UDP_CONN_INFO info)
{
	CallbackGuard guard;
	if (!guard)
		return;

	UNREFERENCED_PARAMETER(info);

	DNSHandler::Cancel(id);
	shared_ptr<UDPContext> context;
	{
		lock_guard<mutex> lock(udpContextLock);
		auto found = udpContext.find(id);
		if (found != udpContext.end())
		{
			context = move(found->second);
			udpContext.erase(found);
		}
	}

	if (!context)
		return;

	context->Stop();
}
