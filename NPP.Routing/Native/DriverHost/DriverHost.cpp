#include <windows.h>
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

    fs::path HostDirectory()
    {
        std::wstring path(32768, L'\0');
        auto length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
        if (!length || length == path.size()) return {};
        path.resize(length);
        if (path.starts_with(L"\\\\?\\")) path.erase(0, 4);
        return fs::path(path).parent_path();
    }

    bool IsOwnedDriver(SC_HANDLE service, const fs::path& directory)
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
        return _wcsicmp(path.c_str(), (directory / L"bin" / L"nfdriver.sys").c_str()) == 0;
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

        DWORD Start(const fs::path& directory)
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
                    if (!IsOwnedDriver(previous.get(), directory)) return ERROR_SERVICE_EXISTS;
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

    void WaitForRelease(HANDLE pipe, HANDLE parent)
    {
        Handle event(CreateEventW(nullptr, TRUE, FALSE, nullptr));
        if (!event) return;
        OVERLAPPED operation{};
        operation.hEvent = event.get();
        BYTE command = 0;
        DWORD received = 0;
        if (ReadFile(pipe, &command, 1, &received, &operation) || GetLastError() != ERROR_IO_PENDING) return;
        HANDLE signals[]{ parent, event.get() };
        WaitForMultipleObjects(ARRAYSIZE(signals), signals, FALSE, INFINITE);
        CancelIoEx(pipe, &operation);
        GetOverlappedResult(pipe, &operation, &received, TRUE);
    }

    DWORD Guard(const wchar_t* processArg, const std::wstring& nonce)
    {
        wchar_t* end = nullptr;
        auto pid = wcstoul(processArg, &end, 10);
        if (!pid || *end || nonce.size() != 32 ||
            !std::all_of(nonce.begin(), nonce.end(), [](wchar_t c) { return iswxdigit(c) != 0; }))
            return ERROR_INVALID_PARAMETER;
        Handle parent(OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
        auto directory = HostDirectory();
        if (!parent || directory.empty()) return ERROR_ACCESS_DENIED;
        // Keep the driver host's token private when connecting to the pipe.
        auto pipePath = L"\\\\.\\pipe\\NPP.DriverHost." + nonce;
        auto rawPipe = CreateFileW(pipePath.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
            OPEN_EXISTING, FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_ANONYMOUS, nullptr);
        if (rawPipe == INVALID_HANDLE_VALUE) return GetLastError();
        Handle pipe(rawPipe);
        ULONG serverPid = 0;
        if (!GetNamedPipeServerProcessId(pipe.get(), &serverPid) || serverPid != pid) return ERROR_ACCESS_DENIED;

        Handle mutex(CreateMutexW(nullptr, FALSE, L"Global\\NPP.DriverHost.Startup"));
        auto lock = mutex ? WaitForSingleObject(mutex.get(), 15000) : WAIT_FAILED;
        if (lock != WAIT_OBJECT_0 && lock != WAIT_ABANDONED)
        {
            WriteStatus(pipe.get(), ERROR_BUSY);
            return ERROR_BUSY;
        }
        SessionDriver driver;
        auto cancelled = WaitForSingleObject(parent.get(), 0) == WAIT_OBJECT_0;
        auto error = cancelled ? ERROR_CANCELLED : driver.Start(directory);
        if (WriteStatus(pipe.get(), error) && !error)
        {
            ProcessTraceSession trace;
            const auto identified = trace.Initialize(parent.get());
            WaitForRelease(pipe.get(), parent.get());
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
        // A normal client has already detached from the SDK. Acknowledge its release
        // request, then send a separate result once SCM has finished unloading the image.
        WriteStatus(pipe.get(), ERROR_SUCCESS);
        auto cleanupError = driver.Release();
        WriteStatus(pipe.get(), cleanupError);
        ReleaseMutex(mutex.get());
        return error ? error : cleanupError;
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 3) return ERROR_INVALID_PARAMETER;
    try { return Guard(argv[1], argv[2]); } catch (...) { return ERROR_UNHANDLED_EXCEPTION; }
}
