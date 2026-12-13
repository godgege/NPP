#include "SocksHelper.h"

#include <mswsock.h>

#include "Utils.h"

extern wstring tgtHost;
extern wstring tgtPort;
extern string tgtUsername;
extern string tgtPassword;

namespace
{
	void CancelSocketIo(SOCKET socket)
	{
		shutdown(socket, SD_BOTH);
		CancelIoEx(reinterpret_cast<HANDLE>(socket), nullptr);
	}

	bool SendAll(SOCKET socket, const char* buffer, int length)
	{
		int sent = 0;
		while (sent < length)
		{
			const int current = send(socket, buffer + sent, length - sent, 0);
			if (current <= 0)
				return false;
			sent += current;
		}
		return true;
	}

	bool ReceiveExact(SOCKET socket, char* buffer, int length)
	{
		int received = 0;
		while (received < length)
		{
			const int current = recv(socket, buffer + received, length - received, 0);
			if (current <= 0)
				return false;
			received += current;
		}
		return true;
	}
}

SOCKET SocksHelper::Connect(SOCKADDR_IN6& peer)
{
	auto client = socket(AF_INET6, SOCK_STREAM, IPPROTO_TCP);
	if (client == INVALID_SOCKET)
	{
		printf("[Redirector][SocksHelper::Connect] Create socket failed: %d\n", WSAGetLastError());
		return INVALID_SOCKET;
	}

	{
		int v6only = 0;
		if (setsockopt(client, IPPROTO_IPV6, IPV6_V6ONLY, (char*)&v6only, sizeof(v6only)) == SOCKET_ERROR)
		{
			printf("[Redirector][SocksHelper::Connect] Set socket option failed: %d\n", WSAGetLastError());

			closesocket(client);
			return INVALID_SOCKET;
		}
	}

	timeval timeout{};
	timeout.tv_sec = 4;

	DWORD peerLength = sizeof(peer);
	if (!WSAConnectByNameW(client, (LPWSTR)tgtHost.c_str(), (LPWSTR)tgtPort.c_str(), NULL, NULL,
		&peerLength, reinterpret_cast<SOCKADDR*>(&peer), &timeout, NULL))
	{
		printf("[Redirector][SocksHelper::Connect] Connect to remote server failed: %d\n", WSAGetLastError());

		closesocket(client);
		return INVALID_SOCKET;
	}

	{
		DWORD returned = 0;

		tcp_keepalive data = { 1, 120000, 10000 };
		WSAIoctl(client, SIO_KEEPALIVE_VALS, &data, sizeof(data), NULL, 0, &returned, NULL, NULL);
	}

	return client;
}

// Connecting a UDP socket selects its local interface and accepts datagrams only from this peer.
SOCKET SocksHelper::OpenDatagramSocket(const SOCKADDR_IN6& peer)
{
	const SOCKET client = socket(peer.sin6_family, SOCK_DGRAM, IPPROTO_UDP);
	if (client == INVALID_SOCKET)
		return INVALID_SOCKET;

	const int v6only = 0;
	const int length = peer.sin6_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
	if ((peer.sin6_family == AF_INET6 && IN6_IS_ADDR_V4MAPPED(&peer.sin6_addr) &&
		setsockopt(client, IPPROTO_IPV6, IPV6_V6ONLY, reinterpret_cast<const char*>(&v6only), sizeof(v6only)) == SOCKET_ERROR) ||
		connect(client, reinterpret_cast<const SOCKADDR*>(&peer), length) == SOCKET_ERROR)
	{
		printf("[Redirector][OpenDatagramSocket] Connecting UDP peer failed: %d\n", WSAGetLastError());
		closesocket(client);
		return INVALID_SOCKET;
	}
	return client;
}

bool SocksHelper::Handshake(SOCKET client)
{
	char buffer[1024];
	memset(buffer, 0, sizeof(buffer));

	/* Client Hello */
	buffer[0] = 0x05;
	buffer[1] = 0x02;
	buffer[2] = 0x00;
	buffer[3] = 0x02;
	if (!SendAll(client, buffer, 4))
	{
		printf("[Redirector][SocksHelper::Handshake] Send client hello failed: %d\n", WSAGetLastError());
		return false;
	}

	/* Server Choice */
	if (!ReceiveExact(client, buffer, 2))
	{
		printf("[Redirector][SocksHelper::Handshake] Receive server choice failed: %d\n", WSAGetLastError());
		return false;
	}

	/* Authentication */
	if (buffer[1] == 0x02)
	{
		memset(buffer, 0, sizeof(buffer));
		buffer[0] = 0x01;

		BYTE ulength = tgtUsername.length() & 0xff;
		BYTE plength = tgtPassword.length() & 0xff;

		/* Username */
		buffer[1] = 0x00;
		if (ulength != 0)
		{
			buffer[1] = ulength;
			memcpy(buffer + 1 + 1, tgtUsername.c_str(), ulength);
		}

		/* Password */
		buffer[1 + 1 + ulength] = 0x00;
		if (plength != 0)
		{
			buffer[1 + 1 + ulength] = plength;
			memcpy(buffer + 1 + 1 + ulength + 1, tgtPassword.c_str(), plength);
		}

		auto length = 1 + 1 + ulength + 1 + plength;
		if (!SendAll(client, buffer, length))
		{
			printf("[Redirector][SocksHelper::Handshake] Send authentication request failed: %d\n", WSAGetLastError());
			return false;
		}

		/* Server Response */
		if (!ReceiveExact(client, buffer, 2))
		{
			printf("[Redirector][SocksHelper::Handshake] Receive server response failed: %d\n", WSAGetLastError());
			return false;
		}

		if (buffer[1] != 0x00)
		{
			puts("[Redirector][SocksHelper::Handshake] Authentication failed");
			return false;
		}
	}
	else if (buffer[1] != 0x00)
	{
		return false;
	}

	return true;
}

bool SocksHelper::SplitAddr(SOCKET client, PSOCKADDR_IN6 addr)
{
	char addrType;
	if (!ReceiveExact(client, reinterpret_cast<char*>(&addrType), 1))
	{
		printf("[Redirector][SocksHelper::SplitAddr] Read address type failed: %d\n", WSAGetLastError());
		return false;
	}

	if (addrType == 0x01)
	{
		auto ipv4 = (PSOCKADDR_IN)addr;
		ipv4->sin_family = AF_INET;

		if (!ReceiveExact(client, reinterpret_cast<char*>(&ipv4->sin_addr), 4))
		{
			printf("[Redirector][SocksHelper::SplitAddr] Read IPv4 address failed: %d\n", WSAGetLastError());
			return false;
		}

		if (!ReceiveExact(client, reinterpret_cast<char*>(&ipv4->sin_port), 2))
		{
			printf("[Redirector][SocksHelper::SplitAddr] Read IPv4 port failed: %d\n", WSAGetLastError());
			return false;
		}
	}
	else if (addrType == 0x04)
	{
		addr->sin6_family = AF_INET6;

		if (!ReceiveExact(client, reinterpret_cast<char*>(&addr->sin6_addr), 16))
		{
			printf("[Redirector][SocksHelper::SplitAddr] Read IPv6 address failed: %d\n", WSAGetLastError());
			return false;
		}

		if (!ReceiveExact(client, reinterpret_cast<char*>(&addr->sin6_port), 2))
		{
			printf("[Redirector][SocksHelper::SplitAddr] Read IPv6 port failed: %d\n", WSAGetLastError());
			return false;
		}
	}
	else
	{
		printf("[Redirector][SocksHelper::SplitAddr] Unsupported address family: %d\n", addrType);
		return false;
	}

	return true;
}

SocksHelper::TCP::~TCP()
{
	Stop();
}

SOCKET SocksHelper::TCP::ConnectToProxy()
{
	unique_ptr<void, decltype(&WSACloseEvent)> event(WSACreateEvent(), WSACloseEvent);
	if (!event)
	{
		printf("[Redirector][SocksHelper::TCP::Connect] Create socket event failed: %d\n", WSAGetLastError());
		return INVALID_SOCKET;
	}

	ADDRINFOEXW hints{};
	hints.ai_socktype = SOCK_STREAM;
	hints.ai_protocol = IPPROTO_TCP;
	PADDRINFOEXW resolved = nullptr;
	OVERLAPPED lookup{};
	lookup.hEvent = event.get();
	int error;
	{
		lock_guard<mutex> lock(this->stateLock);
		if (this->stopping)
			return INVALID_SOCKET;
		error = GetAddrInfoExW(tgtHost.c_str(), tgtPort.c_str(), NS_ALL, nullptr, &hints, &resolved,
			nullptr, &lookup, nullptr, &this->pendingLookup);
	}
	if (error == WSA_IO_PENDING)
	{
		WaitForSingleObject(lookup.hEvent, INFINITE);
		error = GetAddrInfoExOverlappedResult(&lookup);
	}
	unique_ptr<ADDRINFOEXW, decltype(&FreeAddrInfoExW)> addresses(resolved, FreeAddrInfoExW);
	{
		lock_guard<mutex> lock(this->stateLock);
		this->pendingLookup = nullptr;
		if (this->stopping)
			return INVALID_SOCKET;
	}
	if (error != 0)
	{
		printf("[Redirector][SocksHelper::TCP::Connect] Resolve SOCKS5 server failed: %d\n", error);
		return INVALID_SOCKET;
	}

	error = WSAEADDRNOTAVAIL;
	for (auto address = addresses.get(); address != nullptr; address = address->ai_next)
	{
		const SOCKET client = socket(address->ai_family, SOCK_STREAM, IPPROTO_TCP);
		if (client == INVALID_SOCKET)
		{
			error = WSAGetLastError();
			continue;
		}
		error = ConnectSocket(client, *address, event.get());
		if (error == 0)
			return client;

		closesocket(client);
		if (error == WSA_OPERATION_ABORTED)
			return INVALID_SOCKET;
	}

	printf("[Redirector][SocksHelper::TCP::Connect] Connect to SOCKS5 server failed: %d\n", error);
	return INVALID_SOCKET;
}

int SocksHelper::TCP::ConnectSocket(SOCKET client, const ADDRINFOEXW& address, WSAEVENT event)
{
	if (address.ai_family == AF_INET6)
	{
		int v6only = 0;
		if (setsockopt(client, IPPROTO_IPV6, IPV6_V6ONLY, reinterpret_cast<const char*>(&v6only), sizeof(v6only)) == SOCKET_ERROR)
			return WSAGetLastError();
	}

	GUID extension = WSAID_CONNECTEX;
	LPFN_CONNECTEX connectEx = nullptr;
	DWORD transferred = 0;
	if (WSAIoctl(client, SIO_GET_EXTENSION_FUNCTION_POINTER, &extension, sizeof(extension),
		&connectEx, sizeof(connectEx), &transferred, nullptr, nullptr) == SOCKET_ERROR)
		return WSAGetLastError();

	// ConnectEx requires a bound socket. Let Windows choose the local address and port.
	SOCKADDR_IN6 local{};
	local.sin6_family = static_cast<ADDRESS_FAMILY>(address.ai_family);
	const int localLength = address.ai_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
	if (bind(client, reinterpret_cast<const SOCKADDR*>(&local), localLength) == SOCKET_ERROR)
		return WSAGetLastError();

	WSAResetEvent(event);
	OVERLAPPED operation{};
	operation.hEvent = event;
	int error = 0;
	{
		lock_guard<mutex> lock(this->stateLock);
		if (this->stopping)
			return WSA_OPERATION_ABORTED;
		this->pendingSocket = client;
		if (!connectEx(client, address.ai_addr, static_cast<int>(address.ai_addrlen), nullptr, 0, nullptr, &operation))
			error = WSAGetLastError();
	}

	if (error == WSA_IO_PENDING)
	{
		DWORD flags = 0;
		error = WSAGetOverlappedResult(client, &operation, &transferred, TRUE, &flags) ? 0 : WSAGetLastError();
	}
	if (error == 0 && setsockopt(client, SOL_SOCKET, SO_UPDATE_CONNECT_CONTEXT, nullptr, 0) == SOCKET_ERROR)
		error = WSAGetLastError();

	{
		lock_guard<mutex> lock(this->stateLock);
		if (this->stopping)
			error = WSA_OPERATION_ABORTED;
		if (error != 0)
			this->pendingSocket = INVALID_SOCKET;
	}
	return error;
}

// 使用 Windows 默认建连和阻塞读写，沿用系统默认探活设置。
// SOCKS5 协商等待 I/O 完成或取消。由连接生命周期管理退出。
bool SocksHelper::TCP::Connect(PSOCKADDR_IN6 target, ConnectFailure& failure)
{
	failure = {};
	if (target == nullptr || (target->sin6_family != AF_INET && target->sin6_family != AF_INET6))
		return false;

	{
		lock_guard<mutex> lock(this->stateLock);
		if (this->stopping)
			return false;
		if (this->tcpSocket != INVALID_SOCKET)
			return true;
		if (this->activeOperations != 0)
			return false;

		++this->activeOperations;
	}
	OperationLease operation(*this);

	SOCKET client = ConnectToProxy();
	if (client == INVALID_SOCKET)
		return false;

	bool connected = false;
	do
	{
		failure.stage = "handshake";
		if (!SocksHelper::Handshake(client))
			break;

		failure.stage = "targetConnect";
		/* Connect Request */
		if (target->sin6_family == AF_INET)
		{
			char request[10]{};
			request[0] = 0x05;
			request[1] = 0x01;
			request[3] = 0x01;

			auto address = reinterpret_cast<PSOCKADDR_IN>(target);
			memcpy(request + 4, &address->sin_addr, 4);
			memcpy(request + 8, &address->sin_port, 2);

			if (!SendAll(client, request, sizeof(request)))
			{
				printf("[Redirector][SocksHelper::TCP::Connect] Send connect request failed: %d\n", WSAGetLastError());
				break;
			}
		}
		else
		{
			char request[22]{};
			request[0] = 0x05;
			request[1] = 0x01;
			request[3] = 0x04;

			memcpy(request + 4, &target->sin6_addr, 16);
			memcpy(request + 20, &target->sin6_port, 2);

			if (!SendAll(client, request, sizeof(request)))
			{
				printf("[Redirector][SocksHelper::TCP::Connect] Send connect request failed: %d\n", WSAGetLastError());
				break;
			}
		}

		/* Server Response */
		char response[3];
		if (!ReceiveExact(client, response, sizeof(response)))
		{
			printf("[Redirector][SocksHelper::TCP::Connect] Receive server response failed: %d\n", WSAGetLastError());
			break;
		}

		if (response[1] != 0x00)
		{
			failure.reply = static_cast<unsigned char>(response[1]);
			break;
		}

		SOCKADDR_IN6 address{};
		if (!SocksHelper::SplitAddr(client, &address))
			break;

		connected = true;
	} while (false);

	{
		lock_guard<mutex> lock(this->stateLock);
		this->pendingSocket = INVALID_SOCKET;

		if (connected && !this->stopping)
		{
			this->tcpSocket = exchange(client, INVALID_SOCKET);
		}
		else
		{
			connected = false;
		}
	}

	if (client != INVALID_SOCKET)
		closesocket(client);

	return connected;
}

void SocksHelper::TCP::CancelConnect()
{
	lock_guard<mutex> lock(this->stateLock);
	if (this->tcpSocket != INVALID_SOCKET)
		return;
	this->stopping = true;
	CancelPendingOperations();
}

void SocksHelper::TCP::RequestStop()
{
	lock_guard<mutex> lock(this->stateLock);
	this->stopping = true;
	if (this->tcpSocket != INVALID_SOCKET)
		CancelSocketIo(this->tcpSocket);
	CancelPendingOperations();
}

// The operation owner waits for completion before clearing these handles.
void SocksHelper::TCP::CancelPendingOperations()
{
	if (this->pendingLookup != nullptr)
		GetAddrInfoExCancel(&this->pendingLookup);
	if (this->pendingSocket != INVALID_SOCKET)
		CancelSocketIo(this->pendingSocket);
}

void SocksHelper::TCP::Stop()
{
	RequestStop();

	SOCKET client = INVALID_SOCKET;
	SOCKET pending = INVALID_SOCKET;
	{
		unique_lock<mutex> lock(this->stateLock);
		this->stateChanged.wait(lock, [this] { return this->activeOperations == 0; });
		client = exchange(this->tcpSocket, INVALID_SOCKET);
		pending = exchange(this->pendingSocket, INVALID_SOCKET);
	}

	if (client != INVALID_SOCKET)
		closesocket(client);
	if (pending != INVALID_SOCKET && pending != client)
		closesocket(pending);
}

bool SocksHelper::TCP::ShutdownSend()
{
	lock_guard<mutex> lock(this->stateLock);
	return !this->stopping && this->tcpSocket != INVALID_SOCKET && shutdown(this->tcpSocket, SD_SEND) == 0;
}

int SocksHelper::TCP::Send(const char* buffer, int length)
{
	if (buffer == nullptr || length <= 0)
		return SOCKET_ERROR;

	SOCKET client = INVALID_SOCKET;
	if (!BeginSocketOperation(client))
		return SOCKET_ERROR;
	OperationLease operation(*this);
	return send(client, buffer, length, 0);
}

int SocksHelper::TCP::Read(char* buffer, int length)
{
	if (buffer == nullptr || length <= 0)
		return SOCKET_ERROR;

	SOCKET client = INVALID_SOCKET;
	if (!BeginSocketOperation(client))
		return SOCKET_ERROR;
	OperationLease operation(*this);
	return recv(client, buffer, length, 0);
}

bool SocksHelper::TCP::BeginSocketOperation(SOCKET& socket)
{
	lock_guard<mutex> lock(this->stateLock);
	if (this->stopping || this->tcpSocket == INVALID_SOCKET)
		return false;

	socket = this->tcpSocket;
	++this->activeOperations;
	return true;
}

void SocksHelper::TCP::EndSocketOperation()
{
	lock_guard<mutex> lock(this->stateLock);
	--this->activeOperations;
	if (this->activeOperations == 0)
		this->stateChanged.notify_all();
}

SocksHelper::TCP::OperationLease::OperationLease(TCP& owner) noexcept : owner(owner)
{
}

SocksHelper::TCP::OperationLease::~OperationLease()
{
	owner.EndSocketOperation();
}

SocksHelper::UDP::~UDP()
{
	Stop();
}

bool SocksHelper::UDP::Associate()
{
	{
		lock_guard<mutex> lock(this->stateLock);
		if (this->stopping)
			return false;
		if (this->tcpSocket != INVALID_SOCKET)
			return true;

		++this->activeOperations;
	}
	OperationLease operation(*this);

	SOCKADDR_IN6 peer{};
	SOCKET client = SocksHelper::Connect(peer);
	SOCKADDR_IN6 relay{};
	bool associated = false;

	do
	{
		if (client == INVALID_SOCKET)
			break;

		DWORD timeout = 4000;
		setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, reinterpret_cast<const char*>(&timeout), sizeof(timeout));
		setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, reinterpret_cast<const char*>(&timeout), sizeof(timeout));

		if (!SocksHelper::Handshake(client))
			break;

		char buffer[10]{};
		buffer[0] = 0x05;
		buffer[1] = 0x03;
		buffer[3] = 0x01;

		if (!SendAll(client, buffer, 10))
		{
			printf("[Redirector][SocksHelper::UDP::Associate] Send udp associate request failed: %d\n", WSAGetLastError());
			break;
		}

		if (!ReceiveExact(client, buffer, 3))
		{
			printf("[Redirector][SocksHelper::UDP::Associate] Receive udp associate response failed: %d\n", WSAGetLastError());
			break;
		}

		if (buffer[1] != 0x00)
		{
			printf("[Redirector][SocksHelper::UDP::Associate] UDP associate failed: %d\n", buffer[1]);
			break;
		}

		if (!SocksHelper::SplitAddr(client, &relay))
			break;

		// Some servers return an unspecified BND.ADDR to mean their control connection's peer.
		const auto ipv4 = reinterpret_cast<const SOCKADDR_IN*>(&relay);
		if ((relay.sin6_family == AF_INET && ipv4->sin_addr.s_addr == INADDR_ANY) ||
			(relay.sin6_family == AF_INET6 && IN6_IS_ADDR_UNSPECIFIED(&relay.sin6_addr)))
		{
			const auto relayPort = relay.sin6_port;
			relay = peer;
			relay.sin6_port = relayPort;
		}
		associated = true;
	} while (false);

	{
		lock_guard<mutex> lock(this->stateLock);
		if (associated && !this->stopping)
		{
			if (this->tcpSocket == INVALID_SOCKET)
			{
				this->tcpSocket = client;
				this->address = relay;
				client = INVALID_SOCKET;
			}
			associated = true;
		}
		else
		{
			associated = false;
		}

	}

	if (client != INVALID_SOCKET)
		closesocket(client);

	return associated;
}

bool SocksHelper::UDP::CreateUDP()
{
	SOCKADDR_IN6 relay{};
	{
		lock_guard<mutex> lock(this->stateLock);
		if (this->stopping || this->tcpSocket == INVALID_SOCKET)
			return false;
		if (this->udpSocket != INVALID_SOCKET)
			return true;

		relay = this->address;
		++this->activeOperations;
	}
	OperationLease operation(*this);

	SOCKET client = OpenDatagramSocket(relay);
	bool created = client != INVALID_SOCKET;

	{
		lock_guard<mutex> lock(this->stateLock);
		if (created && !this->stopping)
		{
			if (this->udpSocket == INVALID_SOCKET)
			{
				this->udpSocket = client;
				client = INVALID_SOCKET;
			}
			created = true;
		}
		else
		{
			created = false;
		}

	}

	if (client != INVALID_SOCKET)
		closesocket(client);

	return created;
}

bool SocksHelper::UDP::IsAssociated()
{
	lock_guard<mutex> lock(this->stateLock);
	return !this->stopping && this->tcpSocket != INVALID_SOCKET;
}

bool SocksHelper::UDP::IsReady()
{
	lock_guard<mutex> lock(this->stateLock);
	return !this->stopping && this->tcpSocket != INVALID_SOCKET && this->udpSocket != INVALID_SOCKET;
}

bool SocksHelper::UDP::IsStopped()
{
	lock_guard<mutex> lock(this->stateLock);
	return this->stopping;
}

void SocksHelper::UDP::Stop()
{
	SOCKET control = INVALID_SOCKET;
	SOCKET datagram = INVALID_SOCKET;
	{
		unique_lock<mutex> lock(this->stateLock);
		this->stopping = true;
		this->stateChanged.wait(lock, [this] { return this->activeOperations == 0; });

		control = exchange(this->tcpSocket, INVALID_SOCKET);
		datagram = exchange(this->udpSocket, INVALID_SOCKET);
	}

	if (datagram != INVALID_SOCKET)
		closesocket(datagram);
	if (control != INVALID_SOCKET)
		closesocket(control);
}

bool SocksHelper::UDP::BeginSocketOperation(SOCKET& socket, SOCKET* control)
{
	lock_guard<mutex> lock(this->stateLock);
	if (this->stopping || this->udpSocket == INVALID_SOCKET)
		return false;

	socket = this->udpSocket;
	if (control != nullptr)
	{
		if (this->tcpSocket == INVALID_SOCKET)
			return false;
		*control = this->tcpSocket;
	}
	++this->activeOperations;
	return true;
}

void SocksHelper::UDP::EndSocketOperation()
{
	lock_guard<mutex> lock(this->stateLock);
	--this->activeOperations;
	if (this->activeOperations == 0)
		this->stateChanged.notify_all();
}

SocksHelper::UDP::OperationLease::OperationLease(UDP& owner) noexcept : owner(owner)
{
}

SocksHelper::UDP::OperationLease::~OperationLease()
{
	owner.EndSocketOperation();
}

int SocksHelper::UDP::Send(PSOCKADDR_IN6 target, const char* buffer, int length)
{
	if (target == nullptr || buffer == nullptr || length < 0)
		return SOCKET_ERROR;

	if (target->sin6_family != AF_INET && target->sin6_family != AF_INET6)
		return SOCKET_ERROR;

	vector<char> data(3 + 1 + 16 + 2 + static_cast<size_t>(length));
	data[3] = (target->sin6_family == AF_INET) ? 0x01 : 0x04;

	if (target->sin6_family == AF_INET)
	{
		auto ipv4 = (PSOCKADDR_IN)target;

		memcpy(data.data() + 4, &ipv4->sin_addr, 4);
		memcpy(data.data() + 8, &ipv4->sin_port, 2);
	}
	else
	{
		memcpy(data.data() + 4, &target->sin6_addr, 16);
		memcpy(data.data() + 20, &target->sin6_port, 2);
	}

	memcpy(data.data() + 3 + 1 + (target->sin6_family == AF_INET ? 4 : 16) + 2, buffer, length);
	auto dataLength = 3 + 1 + (target->sin6_family == AF_INET ? 4 : 16) + 2 + length;

	SOCKET socket = INVALID_SOCKET;
	if (!BeginSocketOperation(socket))
		return SOCKET_ERROR;
	OperationLease operation(*this);

	auto sent = send(socket, data.data(), dataLength, 0);
	const int socketError = sent == dataLength ? 0 : WSAGetLastError();
	if (sent != dataLength)
	{
		printf("[Redirector][SocksHelper::UDP::Send] Send packet failed: %d\n", socketError);
		return SOCKET_ERROR;
	}

	return length;
}

int SocksHelper::UDP::Read(PSOCKADDR_IN6 target, char* buffer, int length, PTIMEVAL timeout)
{
	if (buffer == nullptr || length <= 0)
		return SOCKET_ERROR;

	SOCKET socket = INVALID_SOCKET;
	SOCKET control = INVALID_SOCKET;
	if (!BeginSocketOperation(socket, &control))
		return SOCKET_ERROR;
	OperationLease operation(*this);

	timeval wait{};
	wait.tv_usec = 200000;
	if (timeout != nullptr)
	{
		auto requested = static_cast<long long>(timeout->tv_sec) * 1000000LL + timeout->tv_usec;
		if (requested < 0)
			requested = 0;
		if (requested < 200000)
		{
			wait.tv_sec = static_cast<long>(requested / 1000000);
			wait.tv_usec = static_cast<long>(requested % 1000000);
		}
	}

	fd_set fds;
	FD_ZERO(&fds);
	FD_SET(socket, &fds);
	FD_SET(control, &fds);
	int ready = select(0, &fds, nullptr, nullptr, &wait);
	if (ready == 0 || ready == SOCKET_ERROR)
		return ready;

	if (FD_ISSET(control, &fds))
		return SOCKET_ERROR;

	int size = recv(socket, buffer, length, 0);
	if (size <= 0)
		return size;

	if (size < 4 || static_cast<unsigned char>(buffer[0]) != 0 ||
		static_cast<unsigned char>(buffer[1]) != 0 || static_cast<unsigned char>(buffer[2]) != 0)
		return SOCKET_ERROR;

	SOCKADDR_IN6 addr{};
	int headerLength = 0;
	if (static_cast<unsigned char>(buffer[3]) == 0x01)
	{
		if (size < 10)
			return SOCKET_ERROR;

		auto ipv4 = (PSOCKADDR_IN)&addr;
		ipv4->sin_family = AF_INET;

		memcpy(&ipv4->sin_addr, buffer + 4, 4);
		memcpy(&ipv4->sin_port, buffer + 8, 2);
		headerLength = 10;
	}
	else if (static_cast<unsigned char>(buffer[3]) == 0x04)
	{
		if (size < 22)
			return SOCKET_ERROR;

		addr.sin6_family = AF_INET6;

		memcpy(&addr.sin6_addr, buffer + 4, 16);
		memcpy(&addr.sin6_port, buffer + 20, 2);
		headerLength = 22;
	}
	else
	{
		return SOCKET_ERROR;
	}

	if (target != NULL)
		memcpy(target, &addr, sizeof(SOCKADDR_IN6));

	auto payloadLength = size - headerLength;
	memmove(buffer, buffer + headerLength, static_cast<size_t>(payloadLength));
	return payloadLength;
}
