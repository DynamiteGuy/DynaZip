// DynaZip Explorer menu.
//
// Adds a "DynaZip" entry to the right-click menu of files and folders, with Add to "name.zip",
// Add to archive..., and for archives Extract here, Extract to "name\" and Open. It does no
// archive work itself: every command starts DynaZip.exe with a verb and a list of the selected
// paths. Registered through the MSIX package manifest (desktop4:FileExplorerContextMenus), which
// is what puts it in the Windows 11 main menu.

#include <windows.h>
#include <shlwapi.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <appmodel.h>

#include <atomic>
#include <memory>
#include <new>
#include <string>
#include <vector>

namespace
{
    // {A6D73974-94B2-407D-8969-746711DC6BFC}: must match the package manifest.
    constexpr CLSID CLSID_DynaZipMenu = {0xa6d73974, 0x94b2, 0x407d, {0x89, 0x69, 0x74, 0x67, 0x11, 0xdc, 0x6b, 0xfc}};

    HMODULE g_module = nullptr;
    std::atomic<long> g_objects{0};
    std::atomic<long> g_locks{0};

    // ------------------------------------------------------------------ helpers

    std::wstring ModuleFolder()
    {
        std::wstring path(MAX_PATH, L'\0');
        for (;;)
        {
            DWORD length = GetModuleFileNameW(g_module, path.data(), static_cast<DWORD>(path.size()));
            if (length == 0) return {};
            if (length < path.size())
            {
                path.resize(length);
                break;
            }
            path.resize(path.size() * 2);
        }

        size_t slash = path.find_last_of(L'\\');
        return slash == std::wstring::npos ? std::wstring{} : path.substr(0, slash);
    }

    std::wstring AppPath() { return ModuleFolder() + L"\\DynaZip.exe"; }

    std::vector<std::wstring> SelectedPaths(IShellItemArray* items)
    {
        std::vector<std::wstring> paths;
        DWORD count = 0;
        if (items == nullptr || FAILED(items->GetCount(&count))) return paths;
        for (DWORD i = 0; i < count; i++)
        {
            IShellItem* item = nullptr;
            if (FAILED(items->GetItemAt(i, &item))) continue;
            PWSTR path = nullptr;
            if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path != nullptr)
            {
                paths.emplace_back(path);
                CoTaskMemFree(path);
            }

            item->Release();
        }

        return paths;
    }

    std::wstring FileName(const std::wstring& path)
    {
        size_t slash = path.find_last_of(L'\\');
        return slash == std::wstring::npos ? path : path.substr(slash + 1);
    }

    std::wstring Lower(std::wstring text)
    {
        CharLowerBuffW(text.data(), static_cast<DWORD>(text.size()));
        return text;
    }

    bool EndsWith(const std::wstring& text, const wchar_t* suffix)
    {
        size_t n = wcslen(suffix);
        return text.size() >= n && text.compare(text.size() - n, n, suffix) == 0;
    }

    bool IsArchive(const std::wstring& path)
    {
        if (PathIsDirectoryW(path.c_str())) return false;
        std::wstring name = Lower(FileName(path));
        if (EndsWith(name, L".zip") || EndsWith(name, L".zipx") || EndsWith(name, L".zip.001")) return true;
        // First part of a .z01, .z02, ... split set.
        return EndsWith(name, L".z01");
    }

    bool AllArchives(const std::vector<std::wstring>& paths)
    {
        if (paths.empty()) return false;
        for (const auto& path : paths)
        {
            if (!IsArchive(path)) return false;
        }

        return true;
    }

    // Name without the archive extensions: "photos.zip" -> "photos", "big.zip.001" -> "big".
    std::wstring ArchiveStem(const std::wstring& path)
    {
        std::wstring name = FileName(path);
        for (const wchar_t* ext : {L".001", L".z01", L".zipx", L".zip"})
        {
            if (EndsWith(Lower(name), ext)) name.resize(name.size() - wcslen(ext));
        }

        return name.empty() ? std::wstring(L"Extracted") : name;
    }

    // Name "Add to" uses, matching the app's choice: the item's name, or its folder's for several.
    std::wstring ZipStem(const std::vector<std::wstring>& paths)
    {
        if (paths.empty()) return L"Archive";
        const std::wstring& first = paths.front();
        if (paths.size() > 1)
        {
            size_t slash = first.find_last_of(L'\\');
            std::wstring folder = slash == std::wstring::npos ? first : first.substr(0, slash);
            std::wstring name = FileName(folder);
            return name.empty() || name.back() == L':' ? std::wstring(L"Archive") : name;
        }

        std::wstring name = FileName(first);
        if (!PathIsDirectoryW(first.c_str()))
        {
            size_t dot = name.find_last_of(L'.');
            if (dot != std::wstring::npos && dot > 0) name.resize(dot);
        }

        return name;
    }

    HRESULT CopyString(const std::wstring& text, LPWSTR* out) { return SHStrDupW(text.c_str(), out); }

    // Writes the paths to a UTF-8 list file the app reads and deletes.
    std::wstring WriteListFile(const std::vector<std::wstring>& paths)
    {
        wchar_t tempFolder[MAX_PATH + 1] = {};
        if (GetTempPathW(MAX_PATH + 1, tempFolder) == 0) return {};
        wchar_t file[MAX_PATH + 1] = {};
        if (GetTempFileNameW(tempFolder, L"dzm", 0, file) == 0) return {};

        std::string utf8;
        for (const auto& path : paths)
        {
            int size = WideCharToMultiByte(CP_UTF8, 0, path.c_str(), static_cast<int>(path.size()), nullptr, 0, nullptr, nullptr);
            if (size <= 0) continue;
            std::string line(static_cast<size_t>(size), '\0');
            WideCharToMultiByte(CP_UTF8, 0, path.c_str(), static_cast<int>(path.size()), line.data(), size, nullptr, nullptr);
            utf8 += line;
            utf8 += "\r\n";
        }

        HANDLE handle = CreateFileW(file, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY, nullptr);
        if (handle == INVALID_HANDLE_VALUE) return {};
        DWORD written = 0;
        BOOL ok = WriteFile(handle, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
        CloseHandle(handle);
        if (!ok || written != utf8.size())
        {
            DeleteFileW(file);
            return {};
        }

        return file;
    }

    std::wstring Quote(const std::wstring& text) { return L"\"" + text + L"\""; }

    // Starts DynaZip with package identity when the menu itself has one (installed from MSIX),
    // otherwise runs the exe next to this DLL.
    HRESULT LaunchApp(const std::wstring& arguments)
    {
        UINT32 length = 0;
        if (GetCurrentPackageFamilyName(&length, nullptr) == ERROR_INSUFFICIENT_BUFFER)
        {
            std::wstring family(length, L'\0');
            if (GetCurrentPackageFamilyName(&length, family.data()) == ERROR_SUCCESS)
            {
                family.resize(wcslen(family.c_str()));
                IApplicationActivationManager* manager = nullptr;
                HRESULT hr = CoCreateInstance(CLSID_ApplicationActivationManager, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&manager));
                if (SUCCEEDED(hr))
                {
                    DWORD process = 0;
                    std::wstring aumid = family + L"!App";
                    hr = manager->ActivateApplication(aumid.c_str(), arguments.c_str(), AO_NONE, &process);
                    manager->Release();
                    if (SUCCEEDED(hr)) return hr;
                }
            }
        }

        std::wstring app = AppPath();
        std::wstring commandLine = Quote(app) + L" " + arguments;
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION process{};
        if (!CreateProcessW(app.c_str(), commandLine.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &process))
        {
            return HRESULT_FROM_WIN32(GetLastError());
        }

        CloseHandle(process.hThread);
        CloseHandle(process.hProcess);
        return S_OK;
    }

    // ------------------------------------------------------------------ commands

    enum class Verb
    {
        AddToZip,
        Add,
        ExtractHere,
        ExtractToFolder,
        Open,
    };

    const wchar_t* VerbArgument(Verb verb)
    {
        switch (verb)
        {
        case Verb::AddToZip: return L"add-to-zip";
        case Verb::Add: return L"add";
        case Verb::ExtractHere: return L"extract-here";
        case Verb::ExtractToFolder: return L"extract-to";
        case Verb::Open: return L"open";
        }

        return L"open";
    }

    // Base for the root entry and its sub-commands: reference counting and the parts that never vary.
    class CommandBase : public IExplorerCommand
    {
    public:
        CommandBase() { ++g_objects; }
        virtual ~CommandBase() { --g_objects; }
        CommandBase(const CommandBase&) = delete;
        CommandBase& operator=(const CommandBase&) = delete;

        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            if (ppv == nullptr) return E_POINTER;
            if (riid == IID_IUnknown || riid == IID_IExplorerCommand)
            {
                *ppv = static_cast<IExplorerCommand*>(this);
                AddRef();
                return S_OK;
            }

            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(++m_refs); }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            long refs = --m_refs;
            if (refs == 0) delete this;
            return static_cast<ULONG>(refs);
        }

        IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override { return CopyString(AppPath() + L",0", icon); }
        IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* tip) override
        {
            *tip = nullptr;
            return E_NOTIMPL;
        }

        // No canonical name: Explorer may merge commands that report the same one.
        IFACEMETHODIMP GetCanonicalName(GUID* name) override
        {
            *name = GUID_NULL;
            return E_NOTIMPL;
        }

    private:
        std::atomic<long> m_refs{1};
    };

    class SubCommand final : public CommandBase
    {
    public:
        explicit SubCommand(Verb verb) : m_verb(verb) {}

        IFACEMETHODIMP GetTitle(IShellItemArray* items, LPWSTR* title) override
        {
            auto paths = SelectedPaths(items);
            switch (m_verb)
            {
            case Verb::AddToZip: return CopyString(L"Add to \"" + ZipStem(paths) + L".zip\"", title);
            case Verb::Add: return CopyString(L"Add to archive...", title);
            case Verb::ExtractHere: return CopyString(L"Extract here", title);
            case Verb::ExtractToFolder:
                return CopyString(paths.size() == 1 ? L"Extract to \"" + ArchiveStem(paths.front()) + L"\\\"" : std::wstring(L"Extract each to its own folder"), title);
            case Verb::Open: return CopyString(L"Open with DynaZip", title);
            }

            return E_UNEXPECTED;
        }

        IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override
        {
            auto paths = SelectedPaths(items);
            bool show = !paths.empty();
            if (m_verb == Verb::ExtractHere || m_verb == Verb::ExtractToFolder) show = show && AllArchives(paths);
            if (m_verb == Verb::Open) show = paths.size() == 1 && AllArchives(paths);
            *state = show ? ECS_ENABLED : ECS_HIDDEN;
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override
        {
            auto paths = SelectedPaths(items);
            if (paths.empty()) return S_OK;
            std::wstring list = WriteListFile(paths);
            if (list.empty()) return E_FAIL;
            return LaunchApp(std::wstring(VerbArgument(m_verb)) + L" --list " + Quote(list));
        }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
        {
            *flags = ECF_DEFAULT;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override
        {
            *commands = nullptr;
            return E_NOTIMPL;
        }

    private:
        Verb m_verb;
    };

    class CommandEnumerator final : public IEnumExplorerCommand
    {
    public:
        explicit CommandEnumerator(std::vector<IExplorerCommand*> commands) : m_commands(std::move(commands)) { ++g_objects; }

        ~CommandEnumerator()
        {
            for (auto* command : m_commands) command->Release();
            --g_objects;
        }

        CommandEnumerator(const CommandEnumerator&) = delete;
        CommandEnumerator& operator=(const CommandEnumerator&) = delete;

        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            if (ppv == nullptr) return E_POINTER;
            if (riid == IID_IUnknown || riid == IID_IEnumExplorerCommand)
            {
                *ppv = static_cast<IEnumExplorerCommand*>(this);
                AddRef();
                return S_OK;
            }

            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override { return static_cast<ULONG>(++m_refs); }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            long refs = --m_refs;
            if (refs == 0) delete this;
            return static_cast<ULONG>(refs);
        }

        IFACEMETHODIMP Next(ULONG count, IExplorerCommand** commands, ULONG* fetched) override
        {
            if (commands == nullptr) return E_POINTER;
            ULONG done = 0;
            while (done < count && m_next < m_commands.size())
            {
                commands[done] = m_commands[m_next++];
                commands[done]->AddRef();
                done++;
            }

            if (fetched != nullptr) *fetched = done;
            return done == count ? S_OK : S_FALSE;
        }

        IFACEMETHODIMP Skip(ULONG count) override
        {
            m_next = (std::min)(m_commands.size(), m_next + count);
            return m_next < m_commands.size() ? S_OK : S_FALSE;
        }

        IFACEMETHODIMP Reset() override
        {
            m_next = 0;
            return S_OK;
        }

        IFACEMETHODIMP Clone(IEnumExplorerCommand** copy) override
        {
            *copy = nullptr;
            return E_NOTIMPL;
        }

    private:
        std::atomic<long> m_refs{1};
        std::vector<IExplorerCommand*> m_commands;
        size_t m_next = 0;
    };

    // The "DynaZip" entry Explorer shows, opening a sub-menu.
    class RootCommand final : public CommandBase
    {
    public:
        IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* title) override { return CopyString(L"DynaZip", title); }

        IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override
        {
            *state = SelectedPaths(items).empty() ? ECS_HIDDEN : ECS_ENABLED;
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray*, IBindCtx*) override { return S_OK; }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
        {
            *flags = ECF_HASSUBCOMMANDS;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override
        {
            std::vector<IExplorerCommand*> list;
            for (Verb verb : {Verb::Open, Verb::ExtractHere, Verb::ExtractToFolder, Verb::AddToZip, Verb::Add})
            {
                auto* command = new (std::nothrow) SubCommand(verb);
                if (command == nullptr)
                {
                    for (auto* made : list) made->Release();
                    return E_OUTOFMEMORY;
                }

                list.push_back(command);
            }

            auto* enumerator = new (std::nothrow) CommandEnumerator(std::move(list));
            if (enumerator == nullptr) return E_OUTOFMEMORY;
            *commands = enumerator;
            return S_OK;
        }
    };

    class ClassFactory final : public IClassFactory
    {
    public:
        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            if (ppv == nullptr) return E_POINTER;
            if (riid == IID_IUnknown || riid == IID_IClassFactory)
            {
                *ppv = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }

            *ppv = nullptr;
            return E_NOINTERFACE;
        }

        // One static instance lives as long as the DLL.
        IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
        IFACEMETHODIMP_(ULONG) Release() override { return 1; }

        IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
        {
            if (ppv == nullptr) return E_POINTER;
            *ppv = nullptr;
            if (outer != nullptr) return CLASS_E_NOAGGREGATION;
            auto* command = new (std::nothrow) RootCommand();
            if (command == nullptr) return E_OUTOFMEMORY;
            HRESULT hr = command->QueryInterface(riid, ppv);
            command->Release();
            return hr;
        }

        IFACEMETHODIMP LockServer(BOOL lock) override
        {
            if (lock) ++g_locks;
            else --g_locks;
            return S_OK;
        }
    };

    ClassFactory g_factory;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
    }

    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, LPVOID* ppv)
{
    if (ppv == nullptr) return E_POINTER;
    *ppv = nullptr;
    if (clsid != CLSID_DynaZipMenu) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}
