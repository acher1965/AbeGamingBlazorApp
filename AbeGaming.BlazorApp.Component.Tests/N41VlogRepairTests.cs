using System.IO.Compression;
using System.Text;
using AbeGamingBlazorApp.Pages;
using AbeGamingBlazorApp.VassalLogs;
using Bunit;
using LzmaNet;
using Microsoft.AspNetCore.Components.Forms;
using SharpCompress.Compressors.Xz;

namespace AbeGaming.BlazorApp.Component.Tests;

public class N41VlogRepairTests : BunitContext
{
    private const char Esc = '\u001b';

    private static readonly string BrokenSavedGame =
        "begin_save" + Esc +
        "+/1/stack/Main Map;100;200;11;@@1\\" + Esc +
        "+/2/stack/null;8368;2180;21;22;@@1\\" + Esc +
        "+/3/stack/null;0;0;31;32;@@1\\" + Esc +
        "end_save";

    private static byte[] CompressXz(byte[] data) =>
        XzCompressor.Compress(data, new XzCompressOptions
        {
            Preset = 6,
            Threads = 1,
            CheckType = XzCheckType.Crc64,
            DictionarySize = 4 * 1024 * 1024
        });

    private static string ModuleData(string name) =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><data version=\"1\"><version>1.03</version><name>{name}</name></data>";

    private static byte[] Vlog(string savedGame, string? moduleName = "North Africa 41", bool xz = true)
    {
        byte[] game = Encoding.UTF8.GetBytes(savedGame);
        using MemoryStream output = new();
        using (ZipArchive zip = new(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(zip, "savedGame", xz ? CompressXz(game) : [.. "!VCSK"u8, .. game]);
            AddEntry(zip, "savedata", Encoding.UTF8.GetBytes("<data><version>3.8.0</version></data>"));
            if (moduleName is not null)
            {
                AddEntry(zip, "moduledata", Encoding.UTF8.GetBytes(ModuleData(moduleName)));
            }
        }
        return output.ToArray();
    }

    private static void AddEntry(ZipArchive zip, string name, byte[] content)
    {
        using Stream stream = zip.CreateEntry(name).Open();
        stream.Write(content);
    }

    private static Dictionary<string, byte[]> Entries(byte[] vlog)
    {
        using ZipArchive zip = new(new MemoryStream(vlog), ZipArchiveMode.Read);
        Dictionary<string, byte[]> entries = [];
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            using Stream stream = entry.Open();
            using MemoryStream copy = new();
            stream.CopyTo(copy);
            entries[entry.FullName] = copy.ToArray();
        }
        return entries;
    }

    private static byte[] Unxz(byte[] xz)
    {
        using XZStream stream = new(new MemoryStream(xz));
        using MemoryStream output = new();
        stream.CopyTo(output);
        return output.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(200_001)]
    public void XzWriter_OutputDecodesToTheInput(int length)
    {
        byte[] data = Enumerable.Repeat((byte)'A', length).ToArray();
        if (length > 1)
        {
            new Random(length).NextBytes(data.AsSpan(length / 2));
        }

        byte[] compressed = CompressXz(data);
        Assert.Equal(data, Unxz(compressed));
        Assert.Equal(data, XzCompressor.Decompress(compressed));
        if (length >= 65536)
        {
            Assert.True(compressed.Length < data.Length);
        }
    }

    [Fact]
    public void Repair_RestoresNullStacksToMainMap_AndKeepsEverythingElse()
    {
        byte[] original = Vlog(BrokenSavedGame);
        byte[] input = (byte[])original.Clone();

        N41VlogRepairResult result = N41VlogRepair.Repair(input);

        Assert.Equal(2, result.RepairedStacks);
        Assert.Equal(1, result.ZeroCoordinateStacks);
        Assert.Equal(original, input);
        Assert.NotNull(result.FixedFile);

        Dictionary<string, byte[]> before = Entries(original);
        Dictionary<string, byte[]> after = Entries(result.FixedFile);
        Assert.Equal(before.Keys, after.Keys);
        Assert.Equal(before["savedata"], after["savedata"]);
        Assert.Equal(before["moduledata"], after["moduledata"]);
        Assert.Equal(
            BrokenSavedGame.Replace("/stack/null;", "/stack/Main Map;"),
            Encoding.UTF8.GetString(Unxz(after["savedGame"])));
    }

    [Fact]
    public void Repair_WithNoNullStacks_ProducesNoFile()
    {
        N41VlogRepairResult result = N41VlogRepair.Repair(Vlog("begin_save" + Esc + "+/1/stack/Main Map;1;2;3;@@1\\"));

        Assert.Equal(new N41VlogRepairResult(null, 0, 0), result);
    }

    [Theory]
    [InlineData("not a zip", "not a valid archive")]
    [InlineData("legacy", "older Vassal save format")]
    [InlineData("other module", "\"Paths of Glory\"")]
    [InlineData("no module", "does not say which module")]
    public void Repair_RejectsFilesItCannotRepair(string kind, string expectedMessage)
    {
        byte[] input = kind switch
        {
            "not a zip" => "hello"u8.ToArray(),
            "legacy" => Vlog(BrokenSavedGame, xz: false),
            "other module" => Vlog(BrokenSavedGame, "Paths of Glory"),
            _ => Vlog(BrokenSavedGame, moduleName: null),
        };

        N41VlogRepairException ex = Assert.Throws<N41VlogRepairException>(() => N41VlogRepair.Repair(input));
        Assert.Contains(expectedMessage, ex.Message);
    }

    [Theory]
    [InlineData("68 ax t6i2.vlog", "68 ax t6i2 fixed.vlog")]
    [InlineData("log", "log fixed.vlog")]
    public void FixedFileName_AppendsFixed(string original, string expected)
    {
        Assert.Equal(expected, N41VlogRepair.FixedFileName(original));
    }

    [Fact]
    public void Page_WithoutFilePickers_RepairsAnUploadAndDownloadsIt()
    {
        JSInterop.Setup<bool>("abegamingVlog.canUseFilePickers").SetResult(false);
        JSInterop.SetupVoid("abegamingVlog.download", _ => true).SetVoidResult();
        IRenderedComponent<RestoreN41VlogPage> cut = Render<RestoreN41VlogPage>();
        Assert.True(cut.Find("#vlogFix").HasAttribute("disabled"));

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary(Vlog(BrokenSavedGame), "68 ax.vlog"));

        cut.WaitForAssertion(() => Assert.Contains("2", cut.Find("#vlogFound").TextContent));
        Assert.Contains("1 of these stacks has", cut.Find("#vlogZeroWarning").TextContent);

        cut.Find("#vlogFix").Click();

        JSRuntimeInvocation download = JSInterop.VerifyInvoke("abegamingVlog.download");
        Assert.Equal("68 ax fixed.vlog", download.Arguments[0]);
        cut.WaitForAssertion(() => Assert.Contains("Downloaded", cut.Find("#vlogStatus").TextContent));
    }

    [Fact]
    public void Page_ShowsAnError_ForAnotherModule()
    {
        JSInterop.Setup<bool>("abegamingVlog.canUseFilePickers").SetResult(false);
        IRenderedComponent<RestoreN41VlogPage> cut = Render<RestoreN41VlogPage>();

        cut.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary(Vlog(BrokenSavedGame, "Paths of Glory"), "pog.vlog"));

        cut.WaitForAssertion(() => Assert.Contains("Paths of Glory", cut.Find("#vlogError").TextContent));
        Assert.True(cut.Find("#vlogFix").HasAttribute("disabled"));
    }
}
