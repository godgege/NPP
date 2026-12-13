#include "TCPHandler.h"

#include <array>

namespace
{
	constexpr long ACCEPT_POLL_MICROSECONDS = 200000;
	using ProcessHandle = unique_ptr<void, decltype(&CloseHandle)>;

	class TCPConnection
	{
	public:
		TCPConnection(SOCKET client, const SOCKADDR_IN6& target, ProcessHandle process,
			ENDPOINT_ID id, DWORD processId, wstring processName, DownloadCounter downloads) :
			clientSocket(client), target(target), clientProcess(move(process)), id(id), processId(processId),
			processName(move(processName)), downloads(move(downloads))
		{
		}

		~TCPConnection()
		{
			if (processWait != nullptr)
			{
				SetThreadpoolWait(processWait, nullptr, nullptr);
				WaitForThreadpoolWaitCallbacks(processWait, TRUE);
				CloseThreadpoolWait(processWait);
			}
			RequestStop();
			Join();
			CloseClient();
		}

		TCPConnection(const TCPConnection&) = delete;
		TCPConnection& operator=(const TCPConnection&) = delete;

		void Start()
		{
			if (clientProcess)
			{
				processWait = CreateThreadpoolWait(OnClientProcessExit, this, nullptr);
				if (processWait != nullptr)
					SetThreadpoolWait(processWait, clientProcess.get(), nullptr);
			}
			worker = thread([this] { Run(); });
		}

		void RequestStop()
		{
			stopping.store(true, memory_order_release);
			{
				lock_guard<mutex> lock(clientLock);
				if (clientSocket != INVALID_SOCKET)
				{
					shutdown(clientSocket, SD_BOTH);
					CancelIoEx(reinterpret_cast<HANDLE>(clientSocket), nullptr);
				}
			}
			remote.RequestStop();
		}

		void ClientClosed()
		{
			bool cancelRelay;
			{
				lock_guard<mutex> lock(clientLock);
				clientClosed = true;
				// A reset can arrive while the upload worker is blocked in the upstream send.
				WSAPOLLFD socketState{ clientSocket, POLLRDNORM, 0 };
				cancelRelay = clientSendFinished ||
					(clientSocket != INVALID_SOCKET && WSAPoll(&socketState, 1, 0) > 0 && (socketState.revents & POLLERR) != 0);
			}
			remote.CancelConnect();
			if (cancelRelay)
				RequestStop();
		}

		void Join()
		{
			if (worker.joinable())
				worker.join();
		}

		bool Finished() const noexcept
		{
			return finished.load(memory_order_acquire);
		}

	private:
		static void CALLBACK OnClientProcessExit(PTP_CALLBACK_INSTANCE, void* context, PTP_WAIT, TP_WAIT_RESULT)
		{
			static_cast<TCPConnection*>(context)->ClientClosed();
		}

		// 目标：按进程重定向后透明转发，尽量保留应用可见的 Windows TCP 行为。
		// 建连和重传由 Windows TCP 栈负责，等待多久由应用决定。
		// 空闲时继续等待。收到正常 EOF 时只关闭对应的发送方向，反向继续转发。
		// 显式停止或致命错误时，取消等待并释放连接。
		void Run() noexcept
		{
			thread uploadWorker;
			try
			{
				SocksHelper::TCP::ConnectFailure failure;
				const bool connected = !stopping.load(memory_order_acquire) && remote.Connect(&target, failure);
				if (!connected && !stopping.load(memory_order_acquire))
					LogProxyFailure(failure);
				if (connected && !stopping.load(memory_order_acquire))
				{
					uploadWorker = thread([this] {
						if (!PumpToRemote())
							RequestStop();
					});
					if (!PumpFromRemote())
						RequestStop();
				}
			}
			catch (...)
			{
				printf("[Redirector][TCPHandler::TCPConnection] Worker failed\n");
				RequestStop();
			}

			if (uploadWorker.joinable())
				uploadWorker.join();
			if (sentData || receivedData)
				LogAccess("TCP", {});
			remote.Stop();
			CloseClient();
			finished.store(true, memory_order_release);
		}

		void LogProxyFailure(const SocksHelper::TCP::ConnectFailure& failure)
		{
			{
				lock_guard<mutex> lock(clientLock);
				if (clientClosed)
					return;
			}

			wchar_t address[128]{};
			DWORD addressLength = static_cast<DWORD>(size(address));
			const DWORD targetLength = target.sin6_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
			WSAAddressToStringW(reinterpret_cast<PSOCKADDR>(&target), targetLength, nullptr, address, &addressLength);
			char name[4 * MAX_PATH]{};
			WideCharToMultiByte(CP_UTF8, 0, processName.c_str(), -1, name, sizeof(name), nullptr, nullptr);
			char reply[7]{};
			if (failure.reply >= 0)
				sprintf_s(reply, "[0x%02X]", static_cast<unsigned int>(failure.reply));
			printf("[Redirector][EventHandler][tcpProxyFailed][%llu][%lu][%ls][%s]%s %s\n",
				id, processId, address, failure.stage, reply, name);
			fflush(stdout);
		}

		void LogAccess(const char* protocol, const string& host) noexcept
		{
			if (!accessLogged.exchange(true, memory_order_relaxed))
				WriteTrafficObservation("tcpAccess", id, processId, processName, target, protocol, host);
		}

		void ObserveRequest(const char* buffer, int length) noexcept
		{
			if (!targetName) return;
			try
			{
				const auto host = targetName->Observe(string_view(buffer, static_cast<size_t>(length)));
				if (!host) return;
				LogAccess(host->empty() ? "TCP" : targetName->Protocol(), *host);
			}
			catch (...)
			{
				LogAccess("TCP", {});
			}
			targetName.reset();
		}

		bool PumpFromRemote()
		{
			char buffer[16384];
			while (!stopping.load(memory_order_acquire))
			{
				const int length = remote.Read(buffer, sizeof(buffer));
				if (length == 0)
				{
					lock_guard<mutex> lock(clientLock);
					return clientSocket != INVALID_SOCKET && shutdown(clientSocket, SD_SEND) == 0;
				}
				if (length == SOCKET_ERROR || !SendAllClient(buffer, length))
					return false;
				receivedData = true;
				if (!outboundStarted.load(memory_order_acquire))
					LogAccess("TCP", {});
			}
			return false;
		}

		bool PumpToRemote()
		{
			char buffer[16384];
			while (!stopping.load(memory_order_acquire))
			{
				SOCKET client = INVALID_SOCKET;
				{
					lock_guard<mutex> lock(clientLock);
					client = clientSocket;
				}
				if (client == INVALID_SOCKET)
					return false;

				const int length = recv(client, buffer, sizeof(buffer), 0);
				if (length == 0)
				{
					if (!remote.ShutdownSend())
						return false;
					// Drain queued client bytes before stopping delivery to a closed endpoint.
					lock_guard<mutex> lock(clientLock);
					clientSendFinished = true;
					return !clientClosed;
				}
				if (length == SOCKET_ERROR)
					return false;
				outboundStarted.store(true, memory_order_release);
				if (!SendAllRemote(buffer, length))
					return false;
				sentData = true;
				ObserveRequest(buffer, length);
			}
			return false;
		}

		bool SendAllClient(const char* buffer, int length)
		{
			int sent = 0;
			while (sent < length && !stopping.load(memory_order_acquire))
			{
				SOCKET client = INVALID_SOCKET;
				{
					lock_guard<mutex> lock(clientLock);
					client = clientSocket;
				}
				if (client == INVALID_SOCKET)
					return false;

				const int current = send(client, buffer + sent, length - sent, 0);
				if (current <= 0)
					return false;
				downloads->fetch_add(current, memory_order_relaxed);
				sent += current;
			}
			return sent == length;
		}

		bool SendAllRemote(const char* buffer, int length)
		{
			int sent = 0;
			while (sent < length && !stopping.load(memory_order_acquire))
			{
				const int current = remote.Send(buffer + sent, length - sent);
				if (current <= 0)
					return false;
				sent += current;
			}
			return sent == length;
		}

		void CloseClient()
		{
			SOCKET client = INVALID_SOCKET;
			{
				lock_guard<mutex> lock(clientLock);
				client = exchange(clientSocket, INVALID_SOCKET);
			}
			if (client != INVALID_SOCKET)
				closesocket(client);
		}

		mutex clientLock;
		SOCKET clientSocket = INVALID_SOCKET;
		bool clientClosed = false;
		bool clientSendFinished = false;
		SOCKADDR_IN6 target{};
		ProcessHandle clientProcess;
		const ENDPOINT_ID id;
		const DWORD processId;
		const wstring processName;
		const DownloadCounter downloads;
		optional<TcpTargetName> targetName{ in_place };
		atomic_bool accessLogged = false;
		atomic_bool outboundStarted = false;
		bool sentData = false;
		bool receivedData = false;
		PTP_WAIT processWait = nullptr;
		SocksHelper::TCP remote;
		atomic_bool stopping = false;
		atomic_bool finished = false;
		thread worker;
	};

	mutex lifecycleLock;
	mutex stateLock;
	struct Listener
	{
		SOCKET socket = INVALID_SOCKET;
		USHORT port = 0; // Network byte order, ready for the driver redirect.
	};
	using Listeners = array<Listener, 2>; // IPv4 and IPv6 loopback, each on its own ephemeral port.
	Listeners listeners{};
	thread acceptWorker;

	struct RouteKey
	{
		int family;
		USHORT port;

		bool operator<(const RouteKey& other) const noexcept
		{
			return family < other.family || (family == other.family && port < other.port);
		}
	};

	struct PendingRoute
	{
		ENDPOINT_ID id;
		DWORD processId;
		SOCKADDR_IN6 target;
		ProcessHandle process;
		wstring processName;
		DownloadCounter downloads;
	};

	map<RouteKey, PendingRoute> routes;
	map<ENDPOINT_ID, shared_ptr<TCPConnection>> connections;

	RouteKey GetRouteKey(const SOCKADDR_IN6& address)
	{
		if (address.sin6_family == AF_INET)
			return { AF_INET, reinterpret_cast<const SOCKADDR_IN*>(&address)->sin_port };
		return { AF_INET6, address.sin6_port };
	}

	bool IsAccepting()
	{
		lock_guard<mutex> lock(stateLock);
		return listeners[0].socket != INVALID_SOCKET;
	}

	void JoinContexts(vector<shared_ptr<TCPConnection>>& contexts)
	{
		for (const auto& context : contexts)
			context->RequestStop();
		for (const auto& context : contexts)
			context->Join();
	}

	void ReapFinished()
	{
		vector<shared_ptr<TCPConnection>> finished;
		{
			lock_guard<mutex> lock(stateLock);
			for (auto connection = connections.begin(); connection != connections.end();)
			{
				if (connection->second->Finished())
				{
					finished.emplace_back(move(connection->second));
					connection = connections.erase(connection);
				}
				else
				{
					++connection;
				}
			}
		}

		for (const auto& context : finished)
			context->Join();
	}

	void RegisterConnection(SOCKET accepted)
	{
		SOCKADDR_IN6 peer{};
		int peerLength = sizeof(peer);
		if (getpeername(accepted, reinterpret_cast<PSOCKADDR>(&peer), &peerLength) == SOCKET_ERROR)
		{
			closesocket(accepted);
			return;
		}

		u_long blocking = 0;
		if (ioctlsocket(accepted, FIONBIO, &blocking) == SOCKET_ERROR)
		{
			printf("[Redirector][TCPHandler::Accept] Set accepted socket blocking failed: %d\n", WSAGetLastError());
			closesocket(accepted);
			return;
		}

		shared_ptr<TCPConnection> context;
		try
		{
			lock_guard<mutex> lock(stateLock);
			const auto route = routes.find(GetRouteKey(peer));
			if (listeners[0].socket == INVALID_SOCKET || route == routes.end())
			{
				closesocket(accepted);
				return;
			}

			auto [id, processId, target, process, processName, downloads] = move(route->second);
			routes.erase(route);
			context = make_shared<TCPConnection>(accepted, target, move(process), id, processId, move(processName), move(downloads));
			accepted = INVALID_SOCKET;
			if (!connections.emplace(id, context).second)
				return;

			try
			{
				context->Start();
			}
			catch (...)
			{
				connections.erase(id);
				throw;
			}
		}
		catch (...)
		{
			printf("[Redirector][TCPHandler::Accept] Unable to start connection worker\n");
			if (accepted != INVALID_SOCKET)
				closesocket(accepted);
		}
	}

	void AcceptLoop(Listeners active)
	{
		while (IsAccepting())
		{
			ReapFinished();

			fd_set readable;
			FD_ZERO(&readable);
			for (const auto& listener : active)
				FD_SET(listener.socket, &readable);
			timeval timeout{};
			timeout.tv_usec = ACCEPT_POLL_MICROSECONDS;

			const int ready = select(0, &readable, nullptr, nullptr, &timeout);
			if (ready == 0)
				continue;
			if (ready == SOCKET_ERROR)
			{
				if (IsAccepting())
					printf("[Redirector][TCPHandler::Accept] Select failed: %d\n", WSAGetLastError());
				return;
			}
			if (!IsAccepting())
				return;

			for (const auto& listener : active)
			{
				if (!FD_ISSET(listener.socket, &readable))
					continue;
				const SOCKET accepted = accept(listener.socket, nullptr, nullptr);
				if (accepted != INVALID_SOCKET)
					RegisterConnection(accepted);
				else
				{
					const int error = WSAGetLastError();
					if (error == WSAEWOULDBLOCK || error == WSAECONNRESET)
						continue;
					if (IsAccepting())
						printf("[Redirector][TCPHandler::Accept] Accept client failed: %d\n", error);
					return;
				}
			}
		}
	}

	bool OpenLoopbackListener(Listener& listener, ADDRESS_FAMILY family)
	{
		listener.socket = socket(family, SOCK_STREAM, IPPROTO_TCP);
		if (listener.socket == INVALID_SOCKET)
			return false;

		SOCKADDR_IN6 address{};
		auto ipv4 = reinterpret_cast<SOCKADDR_IN*>(&address);
		int length = sizeof(address);
		if (family == AF_INET)
		{
			ipv4->sin_family = AF_INET;
			ipv4->sin_addr.s_addr = htonl(INADDR_LOOPBACK);
			length = sizeof(*ipv4);
		}
		else
			IN6ADDR_SETLOOPBACK(&address);

		u_long nonBlocking = 1;
		if (bind(listener.socket, reinterpret_cast<SOCKADDR*>(&address), length) == SOCKET_ERROR ||
			listen(listener.socket, 1024) == SOCKET_ERROR ||
			ioctlsocket(listener.socket, FIONBIO, &nonBlocking) == SOCKET_ERROR ||
			getsockname(listener.socket, reinterpret_cast<SOCKADDR*>(&address), &length) == SOCKET_ERROR)
			return false;

		listener.port = family == AF_INET ? ipv4->sin_port : address.sin6_port;
		return true;
	}

	void CloseListeners(const Listeners& active)
	{
		for (const auto& listener : active)
			if (listener.socket != INVALID_SOCKET)
				closesocket(listener.socket);
	}

	void FreeLocked()
	{
		Listeners activeListeners;
		thread listenerWorker;
		{
			lock_guard<mutex> lock(stateLock);
			activeListeners = exchange(listeners, Listeners{});
			routes.clear();
			if (acceptWorker.joinable())
				listenerWorker = move(acceptWorker);
		}

		if (listenerWorker.joinable())
			listenerWorker.join();
		CloseListeners(activeListeners);

		vector<shared_ptr<TCPConnection>> active;
		{
			lock_guard<mutex> lock(stateLock);
			active.reserve(connections.size());
			for (auto& connection : connections)
				active.emplace_back(move(connection.second));
			connections.clear();
		}

		JoinContexts(active);
	}
}

bool TCPHandler::INIT()
{
	lock_guard<mutex> lifecycle(lifecycleLock);
	FreeLocked();

	Listeners active{};
	if (!OpenLoopbackListener(active[0], AF_INET) || !OpenLoopbackListener(active[1], AF_INET6))
	{
		printf("[Redirector][TCPHandler::INIT] Open loopback listener failed: %d\n", WSAGetLastError());
		CloseListeners(active);
		return false;
	}

	try
	{
		lock_guard<mutex> lock(stateLock);
		listeners = active;
		acceptWorker = thread(AcceptLoop, active);
	}
	catch (...)
	{
		lock_guard<mutex> lock(stateLock);
		listeners = {};
		CloseListeners(active);
		printf("[Redirector][TCPHandler::INIT] Unable to start accept worker\n");
		return false;
	}

	return true;
}

void TCPHandler::FREE()
{
	lock_guard<mutex> lifecycle(lifecycleLock);
	FreeLocked();
}

USHORT TCPHandler::CreateHandler(ENDPOINT_ID id, DWORD processId, SOCKADDR_IN6 client, SOCKADDR_IN6 remote,
	wstring processName, DownloadCounter downloads)
{
	ProcessHandle process(OpenProcess(SYNCHRONIZE, FALSE, processId), CloseHandle);
	lock_guard<mutex> lock(stateLock);
	const auto& listener = listeners[remote.sin6_family == AF_INET ? 0 : 1];
	if (listener.socket == INVALID_SOCKET)
		return 0;
	routes.insert_or_assign(GetRouteKey(client), PendingRoute{ id, processId, remote, move(process), move(processName), move(downloads) });
	return listener.port;
}

bool TCPHandler::DeleteHandler(ENDPOINT_ID id, SOCKADDR_IN6 client)
{
	shared_ptr<TCPConnection> context;
	{
		lock_guard<mutex> lock(stateLock);
		const auto route = routes.find(GetRouteKey(client));
		if (route != routes.end() && route->second.id == id)
		{
			routes.erase(route);
			return true;
		}
		const auto connection = connections.find(id);
		if (connection != connections.end())
			context = connection->second;
	}

	if (context)
		context->ClientClosed();
	ReapFinished();
	return context != nullptr;
}
