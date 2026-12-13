#include "TrafficObservation.h"

#include <algorithm>

namespace
{
	constexpr size_t MaxHeaderBytes = 24 * 1024;

	unsigned int Byte(string_view data, size_t offset)
	{
		return static_cast<unsigned char>(data[offset]);
	}

	size_t Word(string_view data, size_t offset)
	{
		return (Byte(data, offset) << 8) | Byte(data, offset + 1);
	}

	bool IsHostCharacter(char value)
	{
		return (value >= 'a' && value <= 'z') || (value >= 'A' && value <= 'Z') ||
			(value >= '0' && value <= '9') || value == '.' || value == '-' || value == '_';
	}

	string Hostname(string_view value)
	{
		return !value.empty() && value.size() <= 253 && all_of(value.begin(), value.end(), IsHostCharacter)
			? string(value) : string();
	}

	string ReadHttpHost(string_view headers)
	{
		auto lineEnd = headers.find("\r\n");
		if (lineEnd == string_view::npos || headers.substr(0, lineEnd).find(" HTTP/1.") == string_view::npos)
			return {};
		headers.remove_prefix(lineEnd + 2);
		while ((lineEnd = headers.find("\r\n")) != string_view::npos && lineEnd != 0)
		{
			auto line = headers.substr(0, lineEnd);
			if (line.size() >= 5 && _strnicmp(line.data(), "Host:", 5) == 0)
			{
				line.remove_prefix(5);
				while (!line.empty() && (line.front() == ' ' || line.front() == '\t')) line.remove_prefix(1);
				while (!line.empty() && (line.back() == ' ' || line.back() == '\t')) line.remove_suffix(1);
				return Hostname(line.substr(0, line.find(':')));
			}
			headers.remove_prefix(lineEnd + 2);
		}
		return {};
	}

	string ReadServerName(string_view names)
	{
		if (names.size() < 2 || Word(names, 0) != names.size() - 2) return {};
		names.remove_prefix(2);
		while (names.size() >= 3)
		{
			const auto type = Byte(names, 0);
			const auto length = Word(names, 1);
			names.remove_prefix(3);
			if (length > names.size()) return {};
			if (type == 0) return Hostname(names.substr(0, length));
			names.remove_prefix(length);
		}
		return {};
	}

	string ReadClientHello(string_view hello)
	{
		// legacy_version (2), random (32), session id, cipher suites, compression methods.
		if (hello.size() < 35) return {};
		hello.remove_prefix(34);
		const auto sessionLength = Byte(hello, 0);
		if (hello.size() < 1 + sessionLength + 2) return {};
		hello.remove_prefix(1 + sessionLength);
		const auto ciphersLength = Word(hello, 0);
		if (hello.size() < 2 + ciphersLength + 1) return {};
		hello.remove_prefix(2 + ciphersLength);
		const auto compressionLength = Byte(hello, 0);
		if (hello.size() < 1 + compressionLength + 2) return {};
		hello.remove_prefix(1 + compressionLength);
		const auto extensionsLength = Word(hello, 0);
		if (extensionsLength != hello.size() - 2) return {};
		hello.remove_prefix(2);
		while (hello.size() >= 4)
		{
			const auto type = Word(hello, 0);
			const auto length = Word(hello, 2);
			hello.remove_prefix(4);
			if (length > hello.size()) return {};
			if (type == 0) return ReadServerName(hello.substr(0, length));
			hello.remove_prefix(length);
		}
		return {};
	}
}

optional<string> TcpTargetName::Observe(string_view bytes)
{
	pending.append(bytes.substr(0, MaxHeaderBytes - pending.size()));
	if (pending.empty()) return nullopt;

	if (pending[0] == 22)
	{
		while (pending.size() - consumed >= 5)
		{
			const auto record = string_view(pending).substr(consumed);
			if (Byte(record, 0) != 22 || Byte(record, 1) != 3) return string();
			const auto length = Word(record, 3);
			if (length == 0 || length > 16384) return string();
			if (record.size() < 5 + length) break;
			handshake.append(record.substr(5, length));
			consumed += 5 + length;
			if (handshake.size() < 4) continue;
			if (Byte(handshake, 0) != 1) return string();
			const size_t helloLength = (Byte(handshake, 1) << 16) | Word(handshake, 2);
			if (helloLength > MaxHeaderBytes - 4) return string();
			if (handshake.size() >= 4 + helloLength)
				return ReadClientHello(string_view(handshake).substr(4, helloLength));
		}
	}
	else
	{
		constexpr string_view methods[] = { "GET ", "HEAD ", "POST ", "PUT ", "DELETE ", "OPTIONS ", "PATCH ", "CONNECT ", "TRACE " };
		const auto prefix = string_view(pending);
		const auto matches = [prefix](string_view method) { return prefix.starts_with(method) || method.starts_with(prefix); };
		if (!any_of(begin(methods), end(methods), matches)) return string();
		const auto endOfHeaders = pending.find("\r\n\r\n");
		if (endOfHeaders != string::npos) return ReadHttpHost(prefix.substr(0, endOfHeaders + 4));
	}

	return pending.size() == MaxHeaderBytes ? optional<string>(string()) : nullopt;
}

string ReadDnsQuestion(string_view packet)
{
	if (packet.size() < 17 || (Byte(packet, 2) & 0x80) != 0 || Word(packet, 4) == 0) return {};
	size_t cursor = 12;
	string name;
	while (cursor < packet.size())
	{
		const auto length = Byte(packet, cursor++);
		if (length == 0)
			return packet.size() - cursor >= 4 ? name : string();
		if (length > 63 || length > packet.size() - cursor || name.size() + length + 1 > 254) return {};
		const auto label = packet.substr(cursor, length);
		if (!all_of(label.begin(), label.end(), IsHostCharacter) || label.find('.') != string_view::npos) return {};
		if (!name.empty()) name.push_back('.');
		name.append(label);
		cursor += length;
	}
	return {};
}

void WriteRuleMatch(ENDPOINT_ID id, DWORD processId, const wstring& processName,
	const wchar_t* source, const wstring& target) noexcept
{
	try
	{
		wstring line = L"[Redirector][EventHandler][";
		line += target.empty() ? L"udpCreated" : L"tcpConnectRequest";
		line += L"][" + to_wstring(id) + L"][" + to_wstring(processId) + L"]";
		if (!target.empty()) line += L"[target " + target + L"]";
		line += L"[match ";
		line += source;
		line += L"] " + processName + L"\n";
		// One UTF-8 write keeps concurrent connections and non-ASCII paths intact.
		string bytes(line.size() * 3, '\0');
		const auto length = WideCharToMultiByte(CP_UTF8, 0, line.data(), static_cast<int>(line.size()),
			bytes.data(), static_cast<int>(bytes.size()), nullptr, nullptr);
		DWORD written = 0;
		if (length > 0) WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), bytes.data(), length, &written, nullptr);
	}
	catch (...) { /* Logging must not interfere with the connection. */ }
}

void WriteTrafficObservation(const char* kind, ENDPOINT_ID id, DWORD processId,
	const wstring& processName, const SOCKADDR_IN6& target, const char* protocol, const string& host) noexcept
{
	wchar_t address[128]{};
	DWORD addressLength = static_cast<DWORD>(size(address));
	auto endpoint = target;
	const DWORD targetLength = endpoint.sin6_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
	WSAAddressToStringW(reinterpret_cast<PSOCKADDR>(&endpoint), targetLength, nullptr, address, &addressLength);
	char name[4 * MAX_PATH]{};
	WideCharToMultiByte(CP_UTF8, 0, processName.c_str(), -1, name, sizeof(name), nullptr, nullptr);
	char line[1600]{};
	const auto length = sprintf_s(line, "[Redirector][EventHandler][%s][%llu][%lu][%ls][%s][%s] %s\n",
		kind, id, processId, address, protocol, host.c_str(), name);
	const auto output = GetStdHandle(STD_OUTPUT_HANDLE);
	DWORD written = 0;
	if (length > 0 && (output == INVALID_HANDLE_VALUE || output == nullptr ||
		!WriteFile(output, line, static_cast<DWORD>(length), &written, nullptr)))
	{
		fputs(line, stdout);
		fflush(stdout);
	}
}
