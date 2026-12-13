#include <windows.h>
#include <appmodel.h>
#include "../ProcessTraceSession.h"
#include <algorithm>
#include <cwctype>
#include <filesystem>
#include <memory>
#include <string>
#include <vector>

namespace fs = std::filesystem;

namespace
{
    constexpr wchar_t driverName[] = L"NppRoutingFilter";
    constexpr wchar_t driverDisplay[] = L"NPP session routing driver";
    constexpr DWORD driverAccess = SERVICE_START | SERVICE_STOP | SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG | DELETE;

    struct CloseKernel { void operator()(void* handle) const { CloseHandle(handle); } };
    struct CloseService { using pointer = SC_HANDLE; void operator()(SC_HANDLE handle) const { CloseServiceHandle(handle); } };
    using Handle = std::unique_ptr<void, CloseKernel>;
    using Service = std::unique_ptr<void, CloseService>;

    SERVICE_STATUS_HANDLE statusHandle = nullptr;
    Handle stopping;
    bool WriteStatus(HANDLE pipe, DWORD status);
    void ReportState(DWORD state, DWORD error = ERROR_SUCCESS);

    fs::path HostDirectory()
    {
        std::wstring path(32768, L'\0');
        auto length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
        if (!length || length == path.size()) return {};
        path.resize(length);
        if (path.starts_with(L"\\\\?\\")) path.erase(0, 4);
        return fs::path(path).parent_path();
    }

    std::wstring FamilyForDirectory(const fs::path& directory)
    {
        UINT32 length = PACKAGE_FAMILY_NAME_MAX_LENGTH + 1;
        wchar_t family[PACKAGE_FAMILY_NAME_MAX_LENGTH + 1]{};
        return PackageFamilyNameFromFullName(directory.filename().c_str(), &length, family) == ERROR_SUCCESS
            ? family : L"";
    }

    bool IsOwnedDriver(SC_HANDLE service, const fs::path& directory, bool packaged)
    {
        DWORD bytes = 0;
        QueryServiceConfigW(service, nullptr, 0, &bytes);
        if (!bytes || GetLastError() != ERROR_INSUFFICIENT_BUFFER) return false;
        std::vector<BYTE> buffer(bytes);
        auto config = reinterpret_cast<QUERY_SERVICE_CONFIGW*>(buffer.data());
        if (!QueryServiceConfigW(service, config, bytes, &bytes) || config->dwServiceType != SERVICE_KERNEL_DRIVER ||
            wcscmp(config->lpDisplayName, driverDisplay) != 0) return false;
        std::wstring image(config->lpBinaryPathName);
        if (!image.starts_with(L"\\??\\")) return false;
        fs::path path(image.substr(4));
        auto previous = path.parent_path().parent_path();
        if (_wcsicmp(path.c_str(), (previous / L"bin" / L"nfdriver.sys").c_str()) != 0) return false;
        if (_wcsicmp(directory.c_str(), previous.c_str()) == 0) return true;
        if (!packaged || _wcsicmp(directory.parent_path().c_str(), previous.parent_path().c_str()) != 0) return false;
        auto family = FamilyForDirectory(directory);
        return !family.empty() && family == FamilyForDirectory(previous);
    }

    DWORD RequestRemoval(SC_HANDLE service)
    {
        // Mark first so SCM also knows to purge the entry at reboot.
        if (!DeleteService(service) && GetLastError() != ERROR_SERVICE_MARKED_FOR_DELETE) return GetLastError();
        SERVICE_STATUS status{};
        if (!QueryServiceStatus(service, &status)) return GetLastError();
        if (status.dwCurrentState != SERVICE_STOPPED && status.dwCurrentState != SERVICE_STOP_PENDING &&
            !ControlService(service, SERVICE_CONTROL_STOP, &status) && GetLastError() != ERROR_SERVICE_NOT_ACTIVE)
            return GetLastError();
        return ERROR_SUCCESS;
    }

    DWORD WaitForUnload(SC_HANDLE service)
    {
        // SCM refreshes a kernel driver's pending state when queried. Closing the last
        // service handle after observing STOPPED permits immediate removal and restart.
        auto deadline = GetTickCount64() + 20000;
        for (;;)
        {
            SERVICE_STATUS status{};
            if (!QueryServiceStatus(service, &status)) return GetLastError();
            if (status.dwCurrentState == SERVICE_STOPPED) return ERROR_SUCCESS;
            if (GetTickCount64() >= deadline) return ERROR_TIMEOUT;
            Sleep(50);
        }
    }

    struct SessionDriver
    {
        Service service;

        DWORD Start(const fs::path& directory, bool packaged)
        {
            Service manager(OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE));
            if (!manager) return GetLastError();
            auto image = L"\\??\\" + (directory / L"bin" / L"nfdriver.sys").wstring();
            const auto deadline = GetTickCount64() + 5000;
            for (;;)
            {
                service.reset(CreateServiceW(manager.get(), driverName, driverDisplay, driverAccess, SERVICE_KERNEL_DRIVER,
                    SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL, image.c_str(), nullptr, nullptr, nullptr, nullptr, nullptr));
                if (service) break;
                auto error = GetLastError();
                if ((error != ERROR_SERVICE_MARKED_FOR_DELETE && error != ERROR_SERVICE_EXISTS) ||
                    GetTickCount64() >= deadline) return error;
                // A dead guardian can leave an incomplete startup. Only recover our exact
                // private driver, using its image, type and display name as ownership checks.
                Service previous(OpenServiceW(manager.get(), driverName, driverAccess));
                if (previous)
                {
                    if (!IsOwnedDriver(previous.get(), directory, packaged)) return ERROR_SERVICE_EXISTS;
                    error = RequestRemoval(previous.get());
                    if (!error) error = WaitForUnload(previous.get());
                    if (error) return error;
                    // Give SCM the retry interval with no open handle to the marked service.
                    previous.reset();
                }
                Sleep(100);
            }
            if (!StartServiceW(service.get(), 0, nullptr)) return GetLastError();
            if (!DeleteService(service.get())) return GetLastError();
            return ERROR_SUCCESS;
        }

        DWORD Release()
        {
            auto error = service ? RequestRemoval(service.get()) : ERROR_SUCCESS;
            if (service && !error) error = WaitForUnload(service.get());
            service.reset();
            return error;
        }

        ~SessionDriver() { Release(); }
    };

    bool IsTrustedCaller(HANDLE parent, const fs::path& directory)
    {
        std::wstring path(32768, L'\0');
        DWORD size = static_cast<DWORD>(path.size());
        if (!QueryFullProcessImageNameW(parent, 0, path.data(), &size)) return false;
        path.resize(size);
        if (_wcsicmp(path.c_str(), (directory / L"NPP.exe").c_str()) != 0) return false;
        UINT32 length = PACKAGE_FULL_NAME_MAX_LENGTH + 1;
        wchar_t fullName[PACKAGE_FULL_NAME_MAX_LENGTH + 1]{};
        if (GetPackageFullName(parent, &length, fullName) != ERROR_SUCCESS ||
            _wcsicmp(directory.filename().c_str(), fullName) != 0) return false;
        HANDLE rawToken = nullptr;
        if (!OpenProcessToken(parent, TOKEN_QUERY, &rawToken)) return false;
        Handle token(rawToken);
        TOKEN_ELEVATION elevation{};
        return GetTokenInformation(token.get(), TokenElevation, &elevation, sizeof(elevation), &size)
            && elevation.TokenIsElevated;
    }

    bool WriteStatus(HANDLE pipe, DWORD status)
    {
        Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!event) return false;
        OVERLAPPED operation{};
        operation.hEvent = event.get();
        DWORD sent = 0;
        if (!WriteFile(pipe, &status, sizeof(status), &sent, &operation) &&
            (GetLastError() != ERROR_IO_PENDING || !GetOverlappedResult(pipe, &operation, &sent, TRUE))) return false;
        return sent == sizeof(status);
    }

    void WaitForRelease(HANDLE pipe, HANDLE parent, bool packaged)
    {
        Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!event) return;
        OVERLAPPED operation{};
        operation.hEvent = event.get();
        BYTE command = 0;
        DWORD received = 0;
        if (ReadFile(pipe, &command, 1, &received, &operation) || GetLastError() != ERROR_IO_PENDING) return;
        HANDLE signals[]{ parent, event.get(), stopping.get() };
        WaitForMultipleObjects(packaged ? 3 : 2, signals, FALSE, INFINITE);
        CancelIoEx(pipe, &operation);
        GetOverlappedResult(pipe, &operation, &received, TRUE);
    }

    DWORD Guard(const wchar_t* processArg, const std::wstring& nonce, bool packaged)
    {
        wchar_t* end = nullptr;
        auto pid = wcstoul(processArg, &end, 10);
        if (!pid || *end || nonce.size() != 32 ||
            !std::all_of(nonce.begin(), nonce.end(), [](wchar_t c) { return iswxdigit(c) != 0; }))
            return ERROR_INVALID_PARAMETER;
        Handle parent(OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
        auto directory = HostDirectory();
        if (!parent || directory.empty()) return ERROR_ACCESS_DENIED;
        // A privileged service connecting to a user's pipe must not lend its token to that server.
        auto pipePath = L"\\\\.\\pipe\\NPP.DriverHost." + nonce;
        auto rawPipe = CreateFileW(pipePath.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS, nullptr);
        if (rawPipe == INVALID_HANDLE_VALUE) return GetLastError();
        Handle pipe(rawPipe);
        ULONG serverPid = 0;
        if (!GetNamedPipeServerProcessId(pipe.get(), &serverPid) || serverPid != pid) return ERROR_ACCESS_DENIED;
        if (packaged && !IsTrustedCaller(parent.get(), directory))
        {
            WriteStatus(pipe.get(), ERROR_ACCESS_DENIED);
            return ERROR_ACCESS_DENIED;
        }

        Handle mutex(CreateMutexW(nullptr, FALSE, L"Global\\NPP.DriverHost.Startup"));
        auto lock = mutex ? WaitForSingleObject(mutex.get(), 15000) : WAIT_FAILED;
        if (lock != WAIT_OBJECT_0 && lock != WAIT_ABANDONED)
        {
            WriteStatus(pipe.get(), ERROR_BUSY);
            return ERROR_BUSY;
        }
        SessionDriver driver;
        auto cancelled = WaitForSingleObject(parent.get(), 0) == WAIT_OBJECT_0 ||
            (packaged && WaitForSingleObject(stopping.get(), 0) == WAIT_OBJECT_0);
        auto error = cancelled ? ERROR_CANCELLED : driver.Start(directory, packaged);
        if (WriteStatus(pipe.get(), error) && !error)
        {
            ProcessTraceSession trace;
            const auto identified = trace.Initialize(parent.get());
            WaitForRelease(pipe.get(), parent.get(), packaged);
            // A broken pipe can precede the process handle being signalled. The driver lease
            // has ended in either case, and the next lease cannot start until we release the mutex.
            if (identified)
            {
                const std::wstring sessionName(trace.name);
                ControlTraceW(0, sessionName.c_str(), &trace.properties, EVENT_TRACE_CONTROL_STOP);
            }
        }
        // With a routing client attached, STOP_PENDING lasts until its last device handle
        // closes. If the client died during startup the driver can unload immediately.
        if (packaged) ReportState(SERVICE_STOP_PENDING);
        // A normal client has already detached from the SDK. Acknowledge its release
        // request, then send a separate result once SCM has finished unloading the image.
        WriteStatus(pipe.get(), ERROR_SUCCESS);
        auto cleanupError = driver.Release();
        WriteStatus(pipe.get(), cleanupError);
        ReleaseMutex(mutex.get());
        return error ? error : cleanupError;
    }

    void ReportState(DWORD state, DWORD error)
    {
        SERVICE_STATUS status{};
        status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
        status.dwCurrentState = state;
        status.dwControlsAccepted = state == SERVICE_RUNNING ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN : 0;
        status.dwWin32ExitCode = error;
        if (state == SERVICE_STOP_PENDING) { status.dwCheckPoint = 1; status.dwWaitHint = 20000; }
        SetServiceStatus(statusHandle, &status);
    }

    void WINAPI Control(DWORD control)
    {
        if (control == SERVICE_CONTROL_STOP || control == SERVICE_CONTROL_SHUTDOWN)
        {
            ReportState(SERVICE_STOP_PENDING);
            SetEvent(stopping.get());
        }
    }

    void WINAPI RunService(DWORD count, wchar_t** args)
    {
        statusHandle = RegisterServiceCtrlHandlerW(args[0], Control);
        if (!statusHandle) return;
        stopping.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (count != 3 || !stopping) { ReportState(SERVICE_STOPPED, ERROR_INVALID_PARAMETER); return; }
        ReportState(SERVICE_RUNNING);
        DWORD result = ERROR_UNHANDLED_EXCEPTION;
        try { result = Guard(args[1], args[2], true); } catch (...) {}
        ReportState(SERVICE_STOPPED, result);
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc == 3)
    {
        try { return Guard(argv[1], argv[2], false); } catch (...) { return ERROR_UNHANDLED_EXCEPTION; }
    }
    wchar_t ownProcess[] = L"";
    SERVICE_TABLE_ENTRYW services[] = {{ ownProcess, RunService }, { nullptr, nullptr }};
    return StartServiceCtrlDispatcherW(services) ? 0 : GetLastError();
}
