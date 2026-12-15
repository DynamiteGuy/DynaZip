using System.IO.Compression;
using System.Text;
using DynaZip.App.Logic.Services;
using DynaZip.App.Logic.ViewModels;
using DynaZip.Formats.Zip;

namespace DynaZip.Tests;

public class LaunchTests
{
    [Fact]
    public void Parses_verbs_paths_and_list_files()
    {
        using var temp = new TempFolder();
        string a = temp.WriteFile("a.txt", [1]);
        string b = temp.WriteFile("b.txt", [2]);
        string list = temp.WriteFile("list.txt", Encoding.UTF8.GetBytes($"{b}\r\n\r\n{temp.Combine("missing.txt")}\r\n"));

        var request = LaunchRequest.Parse(["add-to-zip", a, "--list", list]);

        Assert.Equal(LaunchAction.AddToZip, request.Action);
        Assert.Equal([a, b], request.Paths);
        Assert.False(File.Exists(list));
        Assert.Equal(LaunchAction.Open, LaunchRequest.Parse([a]).Action);
        Assert.Equal(LaunchAction.None, LaunchRequest.Parse([]).Action);
        Assert.Equal(LaunchAction.None, LaunchRequest.Parse(["extract-here", temp.Combine("nope.zip")]).Action);
    }

    [Fact]
    public void Picks_archive_and_folder_names()
    {
        using var temp = new TempFolder();
        string report = temp.WriteFile("docs/report.docx", [1]);
        string other = temp.WriteFile("docs/other.txt", [1]);

        Assert.Equal(temp.Combine("docs", "report.zip"), LaunchRequest.ZipNameFor([report]));
        Assert.Equal(temp.Combine("docs", "docs.zip"), LaunchRequest.ZipNameFor([report, other]));
        Assert.Equal(temp.Combine("docs.zip"), LaunchRequest.ZipNameFor([temp.Combine("docs")]));

        temp.WriteFile("docs/report.zip", [1]);
        Assert.Equal(temp.Combine("docs", "report (2).zip"), LaunchRequest.ZipNameFor([report]));

        Assert.Equal(temp.Combine("photos"), LaunchRequest.ExtractFolderFor(temp.Combine("photos.zip")));
        Assert.Equal(temp.Combine("photos"), LaunchRequest.ExtractFolderFor(temp.Combine("photos.zip.001")));
    }

    [Fact]
    public async Task Add_to_zip_makes_the_archive_without_asking()
    {
        using var temp = new TempFolder();
        string file = temp.WriteFile("work/notes.txt", Encoding.UTF8.GetBytes("notes"));
        var user = new ScriptedUser { Settings = null };
        using var vm = new MainViewModel(user, temp.Combine("app-temp"));

        await vm.RunAsync(LaunchRequest.Parse(["add-to-zip", file]));

        string zip = temp.Combine("work", "notes.zip");
        Assert.Equal(zip, vm.ArchivePath);
        using var reader = ZipReader.Open(zip);
        Assert.Equal(["notes.txt"], reader.Entries.Select(e => e.Name));
        Assert.Empty(user.Messages);
    }

    [Fact]
    public async Task Extract_here_and_extract_to_folder()
    {
        using var temp = new TempFolder();
        string zip = temp.Combine("box", "photos.zip");
        Directory.CreateDirectory(temp.Combine("box"));
        using (var writer = ZipWriter.Create(zip))
        {
            var data = Encoding.UTF8.GetBytes("pic");
            writer.AddFile("beach.jpg", new MemoryStream(data), DateTimeOffset.Now, CompressionLevel.Optimal, data.Length);
            writer.Finish();
        }

        var user = new ScriptedUser();
        using var vm = new MainViewModel(user, temp.Combine("app-temp"));

        await vm.RunAsync(LaunchRequest.Parse(["extract-to", zip]));
        Assert.Equal("pic", File.ReadAllText(temp.Combine("box", "photos", "beach.jpg")));

        await vm.RunAsync(LaunchRequest.Parse(["extract-here", zip]));
        Assert.Equal("pic", File.ReadAllText(temp.Combine("box", "beach.jpg")));
        Assert.Empty(user.Issues);
    }
}
