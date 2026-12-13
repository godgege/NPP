#pragma once
#include <windows.h>
#include <evntrace.h>
#include <cwchar>

// Both the client and its driver guard can identify this specific client's real-time session.
struct ProcessTraceSession
{
    EVENT_TRACE_PROPERTIES properties{};
    wchar_t name[96]{};

    bool Initialize(HANDLE process)
    {
        FILETIME creation{}, exit{}, kernel{}, user{};
        if (!GetProcessTimes(process, &creation, &exit, &kernel, &user)) return false;
        swprintf_s(name, L"NPP.Process.%lu.%08lx%08lx", GetProcessId(process),
            creation.dwHighDateTime, creation.dwLowDateTime);
        properties.Wnode.BufferSize = sizeof(*this);
        properties.LoggerNameOffset = offsetof(ProcessTraceSession, name);
        return true;
    }
};
