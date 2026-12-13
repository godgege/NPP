#pragma once
#include "Based.h"

#include <optional>
#include <string_view>

using DownloadCounter = shared_ptr<atomic_ullong>;

class TcpTargetName
{
public:
	// nullopt means that more bytes are needed. An empty string means the target is unavailable.
	optional<string> Observe(string_view bytes);
	const char* Protocol() const noexcept { return pending.empty() ? "TCP" : pending[0] == 22 ? "TLS" : "HTTP"; }

private:
	string pending;
	string handshake;
	size_t consumed = 0;
};

string ReadDnsQuestion(string_view packet);
void WriteRuleMatch(ENDPOINT_ID id, DWORD processId, const wstring& processName,
	const wchar_t* source, const wstring& target = {}) noexcept;
void WriteTrafficObservation(const char* kind, ENDPOINT_ID id, DWORD processId,
	const wstring& processName, const SOCKADDR_IN6& target, const char* protocol, const string& host) noexcept;
