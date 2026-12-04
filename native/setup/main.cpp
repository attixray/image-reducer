#include <windows.h>
#include <shellapi.h>
#include <shlobj.h>
#include <tlhelp32.h>
#include <filesystem>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

namespace {
namespace fs = std::filesystem;
constexpr wchar_t title[] = L"Image Reducer Setup";
constexpr wchar_t setupGate[] = L"Local\\ImageReducer.SetupGuard";
constexpr int busyExitCode = ERROR_INSTALL_ALREADY_RUNNING;

struct Handle {
    HANDLE value;
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
};

struct MutexLease {
    HANDLE value;
    ~MutexLease() { ReleaseMutex(value); }
};

struct Resource {
    const void* data;
    DWORD size;
};

Resource resource(WORD id) {
    auto info = FindResourceW(nullptr,MAKEINTRESOURCEW(id),MAKEINTRESOURCEW(10));
    if (!info) throw std::runtime_error("Missing setup resource");
    const auto* data = LockResource(LoadResource(nullptr,info));
    auto size = SizeofResource(nullptr,info);
    if (!data || !size) throw std::runtime_error("Could not load setup resource");
    return {data,size};
}

fs::path installDirectory() {
    PWSTR localAppData = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData,0,nullptr,&localAppData)))
        throw std::runtime_error("Could not read the installation directory");
    std::unique_ptr<wchar_t,decltype(&CoTaskMemFree)> folder(localAppData,CoTaskMemFree);
    const auto id = resource(102);
    return fs::path(folder.get()) / std::wstring(static_cast<const wchar_t*>(id.data),id.size/sizeof(wchar_t));
}

fs::path setupDirectory() {
    std::wstring file(32768,L'\0');
    const auto length = GetModuleFileNameW(nullptr,file.data(),static_cast<DWORD>(file.size()));
    if (!length || length >= file.size()) throw std::runtime_error("Could not locate Setup");
    file.resize(length);
    return fs::path(file).parent_path();
}

bool runningIn(const fs::path& directory) {
    auto root = fs::weakly_canonical(directory).make_preferred().native();
    if (!root.ends_with(L'\\')) root += L'\\';
    const Handle snapshot{CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0)};
    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(entry);
    if (snapshot.value == INVALID_HANDLE_VALUE || !Process32FirstW(snapshot.value,&entry))
        throw std::runtime_error("Could not check running applications");
    do {
        const auto* name = entry.szExeFile;
        const bool app = _wcsicmp(name,L"ImageReducer.exe") == 0 || _wcsicmp(name,L"ImageReducer.Worker.exe") == 0;
        if (!app && _wcsicmp(name,L"Update.exe") != 0) continue;
        const Handle process{OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,entry.th32ProcessID)};
        if (!process.value) {
            if (app && GetLastError() != ERROR_INVALID_PARAMETER) return true;
            continue; // This process exited, or is an inaccessible updater for another application.
        }
        std::wstring path(32768,L'\0');
        auto length = static_cast<DWORD>(path.size());
        if (!QueryFullProcessImageNameW(process.value,0,path.data(),&length)) {
            if (app) return true;
            continue;
        }
        if (length >= root.size() && CompareStringOrdinal(path.data(),static_cast<int>(root.size()),
            root.c_str(),static_cast<int>(root.size()),TRUE) == CSTR_EQUAL) return true;
    } while (Process32NextW(snapshot.value,&entry));
    if (GetLastError() != ERROR_NO_MORE_FILES) throw std::runtime_error("Could not finish checking running applications");
    return false;
}

// Quote a Windows argv item, including embedded quotes and trailing backslashes.
std::wstring quote(std::wstring_view argument) {
    std::wstring result = L"\"";
    std::size_t backslashes = 0;
    for (auto c : argument) {
        if (c == L'\\') { ++backslashes; continue; }
        result.append(c == L'"' ? backslashes*2+1 : backslashes,L'\\');
        result += c;
        backslashes = 0;
    }
    result.append(backslashes*2,L'\\');
    return result + L'"';
}

struct PrivateSetup {
    fs::path folder;
    fs::path executable;

    PrivateSetup() {
        GUID id;
        wchar_t name[40];
        if (FAILED(CoCreateGuid(&id)) || !StringFromGUID2(id,name,40)) throw std::runtime_error("Could not allocate setup workspace");
        folder = fs::temp_directory_path() / (std::wstring(L"ImageReducer-Setup-") + name);
        executable = folder / L"VelopackSetup.exe";
        if (!fs::create_directory(folder)) throw std::runtime_error("Could not create setup workspace");
    }

    ~PrivateSetup() {
        std::error_code ec;
        fs::remove(executable,ec);
        fs::remove(folder,ec);
    }

    void extract() const {
        const auto payload = resource(101);
        const Handle output{CreateFileW(executable.c_str(),GENERIC_WRITE,0,nullptr,CREATE_NEW,FILE_ATTRIBUTE_NORMAL,nullptr)};
        DWORD written = 0;
        if (output.value == INVALID_HANDLE_VALUE || !WriteFile(output.value,payload.data,payload.size,&written,nullptr) || written != payload.size)
            throw std::runtime_error("Could not write the bundled installer");
    }

    int run(const std::vector<std::wstring>& args) const {
        auto command = quote(executable.native());
        for (const auto& argument : args) command += L" " + quote(argument);
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION child{};
        if (!CreateProcessW(executable.c_str(),command.data(),nullptr,nullptr,FALSE,0,nullptr,nullptr,&startup,&child))
            throw std::runtime_error("Could not start the bundled installer");
        const Handle process{child.hProcess}, thread{child.hThread};
        DWORD code = 0;
        if (WaitForSingleObject(process.value,INFINITE) != WAIT_OBJECT_0 || !GetExitCodeProcess(process.value,&code))
            throw std::runtime_error("Could not get the installer result");
        return static_cast<int>(code);
    }
};

int install(std::vector<std::wstring> args, bool& silent) {
    auto directory = installDirectory();
    for (std::size_t i = 0; i < args.size() && args[i] != L"--"; ++i) {
        auto& arg = args[i];
        if (arg == L"--silent" || arg == L"-s" || arg == L"-sv" || arg == L"-vs") silent = true;
        else if (arg == L"--log" || arg == L"-l") { if (i+1 < args.size()) ++i; }
        else if (arg == L"--installto" || arg == L"-t" || arg.starts_with(L"--installto=") || arg.starts_with(L"-t")) {
            std::wstring value;
            if (arg == L"--installto" || arg == L"-t") {
                if (i+1 >= args.size()) throw std::runtime_error("Missing install directory");
                value = args[++i];
            } else value = arg.substr(arg.starts_with(L"--installto=") ? 12 : arg.starts_with(L"-t=") ? 3 : 2);
            if (value.empty()) throw std::runtime_error("Missing install directory");
            directory = (setupDirectory() / fs::path(value)).lexically_normal();
            args[i] = arg == L"--installto" || arg == L"-t" ? directory.native() : L"--installto=" + directory.native();
        }
    }
    const Handle mutex{CreateMutexW(nullptr,FALSE,setupGate)};
    if (!mutex.value) throw std::runtime_error("Could not create setup lock");

    for (;;) {
        const auto wait = WaitForSingleObject(mutex.value,0);
        if (wait == WAIT_OBJECT_0 || wait == WAIT_ABANDONED) {
            const MutexLease lease{mutex.value};
            if (!runningIn(directory)) {
                PrivateSetup setup;
                setup.extract();
                // Older versions cannot wait for the startup lock. Check again before dispatch.
                if (!runningIn(directory)) return setup.run(args);
            }
        } else if (wait != WAIT_TIMEOUT) throw std::runtime_error("Could not acquire setup lock");

        if (silent) return busyExitCode;
        constexpr auto running = L"Image Reducer is still running. Finish or safely abort any conversion in Image Reducer, "
            L"then close the app and choose Retry. Choose Cancel to leave it running.";
        constexpr auto installing = L"Another Image Reducer installation is in progress. Wait for it to finish, then choose Retry.";
        if (MessageBoxW(nullptr,wait == WAIT_TIMEOUT ? installing : running,title,
            MB_RETRYCANCEL | MB_ICONWARNING | MB_DEFBUTTON2 | MB_SETFOREGROUND) != IDRETRY) return ERROR_CANCELLED;
    }
}
}

int WINAPI wWinMain(HINSTANCE,HINSTANCE,PWSTR,int) {
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    int count = 0;
    auto** argv = CommandLineToArgvW(GetCommandLineW(),&count);
    if (!argv) return ERROR_INVALID_PARAMETER;
    std::vector<std::wstring> args(argv+1,argv+count);
    LocalFree(argv);
    bool silent = false;
    try { return install(std::move(args),silent); }
    catch (const std::exception&) {
        if (!silent) MessageBoxW(nullptr,L"Setup could not verify the installation or start the bundled installer.",
            title,MB_OK | MB_ICONERROR | MB_SETFOREGROUND);
        return ERROR_INSTALL_FAILURE;
    }
}
