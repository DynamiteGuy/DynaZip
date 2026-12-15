// Loads DynaZip.ShellExt.dll like Explorer does, builds the menu for a few selections and
// checks which entries show and what they are called. Exits non-zero on the first mismatch.

#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>

#include <cstdio>
#include <string>
#include <vector>

namespace
{
    constexpr CLSID CLSID_DynaZipMenu = {0xa6d73974, 0x94b2, 0x407d, {0x89, 0x69, 0x74, 0x67, 0x11, 0xdc, 0x6b, 0xfc}};
    using GetClassObject = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, void**);
    int g_failures = 0;

    void Check(bool ok, const std::wstring& what)
    {
        wprintf(L"%ls %ls\n", ok ? L"ok  " : L"FAIL", what.c_str());
        if (!ok) g_failures++;
    }

    IShellItemArray* Selection(const std::vector<std::wstring>& paths)
    {
        std::vector<PIDLIST_ABSOLUTE> ids;
        for (const auto& path : paths)
        {
            PIDLIST_ABSOLUTE id = nullptr;
            if (SUCCEEDED(SHParseDisplayName(path.c_str(), nullptr, &id, 0, nullptr))) ids.push_back(id);
        }

        IShellItemArray* array = nullptr;
        SHCreateShellItemArrayFromIDLists(static_cast<UINT>(ids.size()), const_cast<PCIDLIST_ABSOLUTE_ARRAY>(reinterpret_cast<PIDLIST_ABSOLUTE*>(ids.data())), &array);
        for (auto id : ids) CoTaskMemFree(id);
        return array;
    }

    // Titles of the visible sub-commands for a selection.
    std::vector<std::wstring> VisibleTitles(IExplorerCommand* root, IShellItemArray* items)
    {
        std::vector<std::wstring> titles;
        IEnumExplorerCommand* commands = nullptr;
        if (FAILED(root->EnumSubCommands(&commands))) return titles;
        IExplorerCommand* command = nullptr;
        ULONG fetched = 0;
        while (commands->Next(1, &command, &fetched) == S_OK && fetched == 1)
        {
            EXPCMDSTATE state = ECS_HIDDEN;
            command->GetState(items, TRUE, &state);
            if (state != ECS_HIDDEN)
            {
                LPWSTR title = nullptr;
                if (SUCCEEDED(command->GetTitle(items, &title)))
                {
                    titles.emplace_back(title);
                    CoTaskMemFree(title);
                }
            }

            command->Release();
        }

        commands->Release();
        return titles;
    }

    std::wstring Join(const std::vector<std::wstring>& parts)
    {
        std::wstring text;
        for (const auto& part : parts) text += (text.empty() ? L"" : L" | ") + part;
        return text;
    }

    void Touch(const std::wstring& path)
    {
        HANDLE file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
        if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    }
}

int wmain(int argc, wchar_t** argv)
{
    if (argc < 2)
    {
        wprintf(L"usage: DynaZip.ShellExt.Test <path to DynaZip.ShellExt.dll | --installed>\n");
        return 2;
    }

    if (FAILED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED))) return 3;
    IExplorerCommand* root = nullptr;
    HMODULE dll = nullptr;
    if (std::wstring(argv[1]) == L"--installed")
    {
        // The installed package: COM starts the DLL in its surrogate process from the package
        // registration, exactly as Explorer does.
        HRESULT hr = CoCreateInstance(CLSID_DynaZipMenu, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&root));
        wchar_t code[32];
        swprintf_s(code, L"0x%08lX", static_cast<unsigned long>(hr));
        Check(SUCCEEDED(hr), std::wstring(L"package registration activates the menu (") + code + L")");
        if (root == nullptr) return 1;
    }
    else
    {
        dll = LoadLibraryW(argv[1]);
        Check(dll != nullptr, L"DLL loads");
        if (dll == nullptr) return 1;

        auto getClassObject = reinterpret_cast<GetClassObject>(reinterpret_cast<void*>(GetProcAddress(dll, "DllGetClassObject")));
        Check(getClassObject != nullptr, L"DllGetClassObject is exported");
        if (getClassObject == nullptr) return 1;

        IClassFactory* factory = nullptr;
        Check(SUCCEEDED(getClassObject(CLSID_DynaZipMenu, IID_PPV_ARGS(&factory))), L"class factory for the menu CLSID");
        IUnknown* other = nullptr;
        Check(getClassObject(IID_IUnknown, IID_PPV_ARGS(&other)) == CLASS_E_CLASSNOTAVAILABLE, L"other CLSIDs are refused");
        if (factory == nullptr) return 1;

        Check(SUCCEEDED(factory->CreateInstance(nullptr, IID_PPV_ARGS(&root))), L"creates the root command");
        factory->Release();
        if (root == nullptr) return 1;
    }

    LPWSTR title = nullptr;
    root->GetTitle(nullptr, &title);
    Check(title != nullptr && std::wstring(title) == L"DynaZip", L"root is titled DynaZip");
    CoTaskMemFree(title);
    EXPCMDFLAGS flags = 0;
    root->GetFlags(&flags);
    Check((flags & ECF_HASSUBCOMMANDS) != 0, L"root has a sub-menu");

    wchar_t temp[MAX_PATH + 1] = {};
    GetTempPathW(MAX_PATH + 1, temp);
    std::wstring folder = std::wstring(temp) + L"DynaZipMenuTest";
    CreateDirectoryW(folder.c_str(), nullptr);
    std::wstring report = folder + L"\\Report.docx";
    std::wstring notes = folder + L"\\notes.txt";
    std::wstring photos = folder + L"\\Photos.zip";
    std::wstring split = folder + L"\\Big.zip.001";
    Touch(report);
    Touch(notes);
    Touch(photos);
    Touch(split);

    struct Case
    {
        std::vector<std::wstring> paths;
        std::wstring expected;
    };

    const Case cases[] = {
        {{report}, L"Add to \"Report.zip\" | Add to archive..."},
        {{report, notes}, L"Add to \"DynaZipMenuTest.zip\" | Add to archive..."},
        {{folder}, L"Add to \"DynaZipMenuTest.zip\" | Add to archive..."},
        {{photos}, L"Open with DynaZip | Extract here | Extract to \"Photos\\\" | Add to \"Photos.zip\" | Add to archive..."},
        {{photos, split}, L"Extract here | Extract each to its own folder | Add to \"DynaZipMenuTest.zip\" | Add to archive..."},
        {{photos, notes}, L"Add to \"DynaZipMenuTest.zip\" | Add to archive..."},
    };

    for (const auto& test : cases)
    {
        IShellItemArray* items = Selection(test.paths);
        Check(items != nullptr, L"selection made");
        if (items == nullptr) continue;
        EXPCMDSTATE state = ECS_HIDDEN;
        root->GetState(items, TRUE, &state);
        Check(state == ECS_ENABLED, L"root shows");
        std::wstring actual = Join(VisibleTitles(root, items));
        Check(actual == test.expected, L"menu: " + actual);
        items->Release();
    }

    root->Release();
    if (dll != nullptr)
    {
        using CanUnload = HRESULT(STDAPICALLTYPE*)();
        auto canUnload = reinterpret_cast<CanUnload>(reinterpret_cast<void*>(GetProcAddress(dll, "DllCanUnloadNow")));
        Check(canUnload != nullptr && canUnload() == S_OK, L"no objects leak (DllCanUnloadNow)");
    }

    for (const auto& path : {report, notes, photos, split}) DeleteFileW(path.c_str());
    RemoveDirectoryW(folder.c_str());
    CoUninitialize();
    wprintf(L"%d failure(s)\n", g_failures);
    return g_failures == 0 ? 0 : 1;
}
