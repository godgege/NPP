#include "ProcessRules.h"
#include "../ProcessTraceSession.h"
#include <tdh.h>

#pragma comment(lib, "tdh.lib")
#pragma comment(lib, "advapi32.lib")

ProcessOwnership processOwnership;

bool TryGetProcessIdentity(DWORD id, wstring& name, FILETIME& creationTime)
{
	auto process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, id);
	if (!process) return false;
	FILETIME exitTime{}, kernelTime{}, userTime{};
	thread_local wchar_t path[32768];
	DWORD length = _countof(path);
	bool ok = GetProcessTimes(process, &creationTime, &exitTime, &kernelTime, &userTime) &&
		QueryFullProcessImageNameW(process, 0, path, &length);
	CloseHandle(process);
	if (!ok) return false;
	name.assign(path, length);
	auto longLength = GetLongPathNameW(name.c_str(), path, _countof(path));
	if (longLength > 0 && longLength < _countof(path)) name.assign(path, longLength);
	return true;
}

namespace
{
	// Microsoft-Windows-Kernel-Process, WINEVENT_KEYWORD_PROCESS.
	constexpr GUID ProcessProvider{ 0x22fb2cd6, 0x0e7b, 0x422b, { 0xa0, 0xc7, 0x2f, 0xad, 0x1f, 0xd0, 0xe7, 0x16 } };
	ProcessTraceSession session;
	TRACEHANDLE controller = 0;
	TRACEHANDLE consumer = INVALID_PROCESSTRACE_HANDLE;
	thread worker;
	jthread flusher;

	// Process event versions have different field offsets, including for CreateTime.
	bool ReadField(PEVENT_RECORD event, const wchar_t* name, void* buffer, ULONG length)
	{
		PROPERTY_DATA_DESCRIPTOR field{};
		field.PropertyName = reinterpret_cast<ULONGLONG>(name);
		field.ArrayIndex = ULONG_MAX;
		return TdhGetProperty(event, 0, nullptr, 1, &field, length, static_cast<PBYTE>(buffer)) == ERROR_SUCCESS;
	}

	wstring EventImage(PEVENT_RECORD event)
	{
		PROPERTY_DATA_DESCRIPTOR field{};
		field.PropertyName = reinterpret_cast<ULONGLONG>(L"ImageName");
		field.ArrayIndex = ULONG_MAX;
		ULONG bytes = 0;
		if (TdhGetPropertySize(event, 0, nullptr, 1, &field, &bytes) != ERROR_SUCCESS || bytes > 65536)
			return {};
		vector<wchar_t> buffer(bytes / sizeof(wchar_t) + 1);
		if (!ReadField(event, L"ImageName", buffer.data(), bytes)) return {};
		wstring image(buffer.data());
		// A short-lived launcher can already be gone by the time its event is delivered.
		if (image.starts_with(L"\\Device\\"))
		{
			wchar_t drive[] = L"A:";
			wchar_t device[1024];
			for (; drive[0] <= L'Z'; ++drive[0])
			{
				if (!QueryDosDeviceW(drive, device, _countof(device))) continue;
				auto length = wcslen(device);
				if (length < image.size() && image[length] == L'\\' &&
					EqualPath(wstring_view(image).substr(0, length), device))
					return drive + image.substr(length);
			}
		}
		return image;
	}

	void WINAPI OnProcessEvent(PEVENT_RECORD event) noexcept
	{
		try
		{
			auto id = event->EventHeader.EventDescriptor.Id;
			if ((id != 1 && id != 2) || event->EventHeader.ProviderId != ProcessProvider) return;
			DWORD pid = 0;
			ULONGLONG created = 0;
			if (!ReadField(event, L"ProcessID", &pid, sizeof(pid)) ||
				!ReadField(event, L"CreateTime", &created, sizeof(created)) || !created) return;
			if (id == 2)
			{
				processOwnership.Exited(pid, created);
				return;
			}

			auto rules = compiledHandleRules.load();
			DWORD parent = 0;
			if (!rules || !ReadField(event, L"ParentProcessID", &parent, sizeof(parent))) return;
			FILETIME time{};
			wstring image;
			if (!TryGetProcessIdentity(pid, image, time) || CreationKey(time) != created)
				image = EventImage(event);
			processOwnership.Created(pid, created, parent, move(image), *rules);
		}
		catch (...) { /* A malformed event must not terminate the trace consumer. */ }
	}

	void SeedProcesses()
	{
		auto rules = compiledHandleRules.load();
		if (!rules) return;
		struct Entry { DWORD pid; DWORD parent; ULONGLONG created; wstring image; };
		vector<Entry> entries;
		auto snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
		if (snapshot == INVALID_HANDLE_VALUE) return;
		PROCESSENTRY32W process{};
		process.dwSize = sizeof(process);
		for (BOOL more = Process32FirstW(snapshot, &process); more; more = Process32NextW(snapshot, &process))
		{
			FILETIME time{};
			wstring image;
			if (TryGetProcessIdentity(process.th32ProcessID, image, time))
				entries.push_back({ process.th32ProcessID, process.th32ParentProcessID, CreationKey(time), move(image) });
		}
		CloseHandle(snapshot);
		stable_sort(entries.begin(), entries.end(), [](const auto& a, const auto& b) { return a.created < b.created; });
		for (auto& entry : entries)
			processOwnership.Created(entry.pid, entry.created, entry.parent, move(entry.image), *rules);
	}

	ULONG StartSession()
	{
		session = {};
		if (!session.Initialize(GetCurrentProcess())) return GetLastError();
		auto& props = session.properties;
		props.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
		props.Wnode.ClientContext = 1;
		// A single stream preserves order when a short-lived launcher and child run on different CPUs.
		props.LogFileMode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING;
		props.FlushTimer = 1;
		auto status = StartTraceW(&controller, session.name, &props);
		if (status != ERROR_SUCCESS)
		{
			controller = 0;
			return status;
		}
		status = EnableTraceEx2(controller, &ProcessProvider, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
			TRACE_LEVEL_INFORMATION, 0x10, 0, 0, nullptr);
		if (status != ERROR_SUCCESS) return status;
		EVENT_TRACE_LOGFILEW log{};
		log.LoggerName = session.name;
		log.ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD;
		log.EventRecordCallback = OnProcessEvent;
		consumer = OpenTraceW(&log);
		return consumer == INVALID_PROCESSTRACE_HANDLE ? GetLastError() : ERROR_SUCCESS;
	}
}

void StartProcessTracking()
{
	try
	{
		// Subscribe before enumeration so that events during the snapshot are queued.
		auto status = StartSession();
		if (status == ERROR_SUCCESS)
		{
			SeedProcesses();
			worker = thread([] { ProcessTrace(&consumer, 1, nullptr, nullptr); });
			// The default real-time flush can delay process starts for several seconds.
			// Flush off the network callback thread, including when the parent already exited.
			flusher = jthread([](stop_token stop)
			{
				ProcessTraceSession info{};
				info.properties.Wnode.BufferSize = sizeof(info);
				while (!stop.stop_requested())
				{
					this_thread::sleep_for(chrono::milliseconds(100));
					FlushTraceW(controller, nullptr, &info.properties);
				}
			});
			return;
		}
		cerr << "[Redirector] Process event subscription failed (" << status << "), using live parent lookup" << endl;
	}
	catch (...) { cerr << "[Redirector] Unable to initialize process event tracking" << endl; }
	StopProcessTracking();
}

void StopProcessTracking()
{
	if (flusher.joinable())
	{
		flusher.request_stop();
		flusher.join();
	}
	if (controller)
	{
		ControlTraceW(controller, nullptr, &session.properties, EVENT_TRACE_CONTROL_STOP);
		controller = 0;
	}
	if (consumer != INVALID_PROCESSTRACE_HANDLE)
	{
		CloseTrace(consumer);
		if (worker.joinable()) worker.join();
		consumer = INVALID_PROCESSTRACE_HANDLE;
	}
	processOwnership.Clear();
}
