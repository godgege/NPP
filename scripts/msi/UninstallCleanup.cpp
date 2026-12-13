#include <windows.h>
#include <msiquery.h>
#include <sddl.h>
#include <shlobj.h>
#include <taskschd.h>
#include <wrl/client.h>

#include <filesystem>
#include <memory>

namespace
{
    namespace fs = std::filesystem;
    using Microsoft::WRL::ComPtr;
    using BStr = std::unique_ptr<wchar_t, decltype(&SysFreeString)>;

    std::wstring ReadProperty(MSIHANDLE session, const wchar_t* name)
    {
        wchar_t empty{};
        DWORD size = 0;
        if (MsiGetPropertyW(session, name, &empty, &size) != ERROR_MORE_DATA)
            return {};
        std::wstring value(++size, L'\0');
        if (MsiGetPropertyW(session, name, value.data(), &size) != ERROR_SUCCESS)
            return {};
        value.resize(size);
        return value;
    }

    HANDLE OpenUserToken()
    {
        constexpr DWORD access = TOKEN_QUERY | TOKEN_IMPERSONATE | TOKEN_DUPLICATE;
        HANDLE token = nullptr;
        if (!OpenThreadToken(GetCurrentThread(), access, TRUE, &token) && GetLastError() == ERROR_NO_TOKEN)
            OpenProcessToken(GetCurrentProcess(), access, &token);
        return token;
    }

    bool IsUninstallUser(HANDLE token, const std::wstring& userSid)
    {
        PSID rawSid = nullptr;
        if (!ConvertStringSidToSidW(userSid.c_str(), &rawSid))
            return false;
        const std::unique_ptr<void, decltype(&LocalFree)> expectedSid(rawSid, LocalFree);
        if (IsWellKnownSid(rawSid, WinLocalSystemSid) || IsWellKnownSid(rawSid, WinLocalServiceSid) ||
            IsWellKnownSid(rawSid, WinNetworkServiceSid))
            return false;

        struct
        {
            TOKEN_USER user;
            BYTE sid[SECURITY_MAX_SID_SIZE];
        } identity{};
        DWORD size = 0;
        return GetTokenInformation(token, TokenUser, &identity, sizeof(identity), &size) &&
            EqualSid(identity.user.User.Sid, rawSid);
    }

    bool ResetProfile(const fs::path& localAppData)
    {
        if (!localAppData.is_absolute() || !localAppData.has_relative_path())
            return false;

        std::error_code error;
        fs::remove_all(localAppData / L"NPP", error);
        const bool removed = !error;

        // First-run migration reads this directory. A linked parent may belong to another app.
        const auto legacyParent = localAppData / L"NetchX";
        const DWORD attributes = GetFileAttributesW(legacyParent.c_str());
        if (attributes == INVALID_FILE_ATTRIBUTES)
        {
            const auto status = GetLastError();
            return removed && (status == ERROR_FILE_NOT_FOUND || status == ERROR_PATH_NOT_FOUND);
        }
        if ((attributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            return false;
        if ((attributes & FILE_ATTRIBUTE_DIRECTORY) == 0)
            return removed;

        fs::remove_all(legacyParent / L"NPP", error);
        return removed && !error;
    }

    bool IsInstalledNpp(const wchar_t* executable, const fs::path& installFolder)
    {
        if (!executable || !*executable)
            return false;
        const auto path = fs::path(executable).lexically_normal();
        return _wcsicmp(path.c_str(), (installFolder / L"NPP.exe").c_str()) == 0 ||
            _wcsicmp(path.c_str(), (installFolder / L"current" / L"NPP.exe").c_str()) == 0;
    }

    bool RemoveRunEntry(const fs::path& installFolder)
    {
        HKEY key = nullptr;
        if (RegOpenCurrentUser(KEY_READ, &key) != ERROR_SUCCESS)
            return false;
        const std::unique_ptr<std::remove_pointer_t<HKEY>, decltype(&RegCloseKey)> profile(key, RegCloseKey);
        constexpr wchar_t run[] = L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run";
        auto status = RegOpenKeyExW(profile.get(), run, 0, KEY_QUERY_VALUE | KEY_SET_VALUE, &key);
        if (status != ERROR_SUCCESS)
            return status == ERROR_FILE_NOT_FOUND || status == ERROR_PATH_NOT_FOUND;
        const std::unique_ptr<std::remove_pointer_t<HKEY>, decltype(&RegCloseKey)> entry(key, RegCloseKey);

        std::wstring command(32768, L'\0');
        DWORD bytes = static_cast<DWORD>(command.size() * sizeof(wchar_t));
        status = RegGetValueW(entry.get(), nullptr, L"NPP", RRF_RT_REG_SZ | RRF_RT_REG_EXPAND_SZ, nullptr, command.data(), &bytes);
        if (status != ERROR_SUCCESS)
            return status == ERROR_FILE_NOT_FOUND || status == ERROR_UNSUPPORTED_TYPE;

        int count = 0;
        const std::unique_ptr<wchar_t*, decltype(&LocalFree)> args(CommandLineToArgvW(command.c_str(), &count), LocalFree);
        if (!IsInstalledNpp(command.c_str(), installFolder) &&
            (!args || !count || !IsInstalledNpp(args.get()[0], installFolder)))
            return true;
        status = RegDeleteValueW(entry.get(), L"NPP");
        return status == ERROR_SUCCESS || status == ERROR_FILE_NOT_FOUND;
    }

    bool IsTaskUser(IPrincipal* principal, const std::wstring& userSid)
    {
        BSTR name = nullptr;
        const auto result = principal->get_UserId(&name);
        const BStr account(name, SysFreeString);
        if (FAILED(result) || !account || !*account)
            return false;
        if (_wcsicmp(account.get(), userSid.c_str()) == 0)
            return true;

        alignas(SID) BYTE sid[SECURITY_MAX_SID_SIZE]{};
        DWORD sidSize = sizeof(sid);
        wchar_t domain[256]{};
        DWORD domainSize = ARRAYSIZE(domain);
        SID_NAME_USE use{};
        PWSTR text = nullptr;
        if (!LookupAccountNameW(nullptr, account.get(), sid, &sidSize, domain, &domainSize, &use) ||
            !ConvertSidToStringSidW(sid, &text))
            return false;
        const std::unique_ptr<wchar_t, decltype(&LocalFree)> accountSid(text, LocalFree);
        return _wcsicmp(accountSid.get(), userSid.c_str()) == 0;
    }

    bool RemoveStartupTask(ITaskFolder* folder, const std::wstring& name, const std::wstring& userSid,
        const fs::path& installFolder)
    {
        const BStr taskName(SysAllocString(name.c_str()), SysFreeString);
        if (!taskName)
            return false;
        ComPtr<IRegisteredTask> task;
        const auto result = folder->GetTask(taskName.get(), &task);
        if (FAILED(result))
            return result == HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) || result == HRESULT_FROM_WIN32(ERROR_PATH_NOT_FOUND);

        ComPtr<ITaskDefinition> definition;
        ComPtr<IPrincipal> principal;
        ComPtr<IActionCollection> actions;
        LONG count = 0;
        if (FAILED(task->get_Definition(&definition)) || FAILED(definition->get_Principal(&principal)) ||
            FAILED(definition->get_Actions(&actions)) || FAILED(actions->get_Count(&count)))
            return false;
        if (count != 1 || !IsTaskUser(principal.Get(), userSid))
            return true;

        ComPtr<IAction> action;
        ComPtr<IExecAction> executable;
        if (FAILED(actions->get_Item(1, &action)) || FAILED(action.As(&executable)))
            return true;
        BSTR path = nullptr;
        const auto pathResult = executable->get_Path(&path);
        const BStr target(path, SysFreeString);
        if (FAILED(pathResult))
            return false;
        if (!IsInstalledNpp(target.get(), installFolder))
            return true;

        const auto deleted = folder->DeleteTask(taskName.get(), 0);
        return SUCCEEDED(deleted) || deleted == HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
    }

    bool RemoveStartupTasks(const std::wstring& userSid, const fs::path& installFolder)
    {
        struct Apartment
        {
            HRESULT status = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            ~Apartment() { if (SUCCEEDED(status)) CoUninitialize(); }
        } apartment;
        if (FAILED(apartment.status) && apartment.status != RPC_E_CHANGED_MODE)
            return false;

        ComPtr<ITaskService> service;
        ComPtr<ITaskFolder> folder;
        const VARIANT unused{};
        const BStr root(SysAllocString(L"\\"), SysFreeString);
        if (!root || FAILED(CoCreateInstance(CLSID_TaskScheduler, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&service))) ||
            FAILED(service->Connect(unused, unused, unused, unused)) || FAILED(service->GetFolder(root.get(), &folder)))
            return false;

        const bool removed = RemoveStartupTask(folder.Get(), L"NPP Startup - " + userSid, userSid, installFolder);
        return RemoveStartupTask(folder.Get(), L"NPP Startup", userSid, installFolder) && removed;
    }

    void Log(MSIHANDLE session, INSTALLMESSAGE type, const wchar_t* message)
    {
        const MSIHANDLE record = MsiCreateRecord(0);
        if (record)
        {
            MsiRecordSetStringW(record, 0, message);
            MsiProcessMessage(session, type, record);
            MsiCloseHandle(record);
        }
    }
}

extern "C" __declspec(dllexport) UINT __stdcall RemoveNppUserData(MSIHANDLE session)
{
    if (!MsiGetMode(session, MSIRUNMODE_COMMIT))
        return ERROR_SUCCESS;

    try
    {
        const auto userSid = ReadProperty(session, L"UserSID");
        const std::unique_ptr<void, decltype(&CloseHandle)> token(OpenUserToken(), CloseHandle);
        if (token && IsUninstallUser(token.get(), userSid))
        {
            PWSTR path = nullptr;
            const auto result = SHGetKnownFolderPath(FOLDERID_LocalAppData, KF_FLAG_DONT_VERIFY, token.get(), &path);
            const std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> folder(path, CoTaskMemFree);
            const bool removedData = SUCCEEDED(result) && folder && ResetProfile(fs::path(folder.get()));

            const auto installFolder = fs::path(ReadProperty(session, L"CustomActionData")).lexically_normal();
            if (installFolder.is_absolute() && installFolder.has_relative_path())
            {
                const bool removedRunEntry = RemoveRunEntry(installFolder);
                const bool removedTasks = RemoveStartupTasks(userSid, installFolder);
                if (removedData && removedRunEntry && removedTasks)
                {
                    Log(session, INSTALLMESSAGE_INFO, L"NPP user data and startup registrations were removed.");
                    return ERROR_SUCCESS;
                }
            }
        }
    }
    catch (const std::exception&)
    {
    }

    Log(session, INSTALLMESSAGE_WARNING, L"NPP could not remove all user data and startup registrations for this Windows account.");
    return ERROR_SUCCESS;
}
