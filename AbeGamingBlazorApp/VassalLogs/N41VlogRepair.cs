using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using LzmaNet;
using SharpCompress.Compressors.Xz;

namespace AbeGamingBlazorApp.VassalLogs;

/// <summary>Outcome of <see cref="N41VlogRepair.Repair"/> for a readable North Africa '41 log.</summary>
/// <param name="FixedFile">The repaired .vlog, or null when there was nothing to repair.</param>
/// <param name="RepairedStacks">Stacks whose map was restored from "null" to "Main Map".</param>
/// <param name="ZeroCoordinateStacks">Repaired stacks recorded at (0,0): they will show at the top-left of the map.</param>
public sealed record N41VlogRepairResult(byte[]? FixedFile, int RepairedStacks, int ZeroCoordinateStacks);

/// <summary>The file is not a North Africa '41 log this tool can repair; the message says why.</summary>
public sealed class N41VlogRepairException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Repairs North Africa '41 Vassal logs in which Vassal 3.8 recorded some stacks on map "null",
/// which hides them when the log is opened. Only "/stack/null;" is changed to "/stack/Main Map;";
/// coordinates and everything else in the file are kept as they are.
/// </summary>
public static class N41VlogRepair
{
    public const long MaxInputBytes = 32L * 1024 * 1024;
    public const int MaxSavedGameBytes = 128 * 1024 * 1024;
    public const string ModuleName = "North Africa 41";

    private const string SavedGameEntry = "savedGame";
    private const string ModuleDataEntry = "moduledata";

    private static readonly byte[] XzMagic = [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];
    private static readonly byte[] BrokenStack = Encoding.ASCII.GetBytes("/stack/null;");
    private static readonly byte[] BrokenStackAtOrigin = Encoding.ASCII.GetBytes("/stack/null;0;0;");
    private static readonly byte[] FixedStack = Encoding.ASCII.GetBytes("/stack/Main Map;");

    /// <summary>"67 br t6 i2.vlog" becomes "67 br t6 i2 fixed.vlog".</summary>
    public static string FixedFileName(string originalFileName)
    {
        string extension = Path.GetExtension(originalFileName);
        return Path.GetFileNameWithoutExtension(originalFileName) + " fixed" + (extension.Length > 0 ? extension : ".vlog");
    }

    /// <summary>Validates and repairs a .vlog file held in memory. The input array is not modified.</summary>
    /// <exception cref="N41VlogRepairException">The file is invalid, unsupported or from another module.</exception>
    public static N41VlogRepairResult Repair(byte[] vlog)
    {
        ArgumentNullException.ThrowIfNull(vlog);
        if (vlog.Length > MaxInputBytes)
        {
            throw new N41VlogRepairException($"The file is larger than {MaxInputBytes / (1024 * 1024)} MB, too large for a Vassal log.");
        }

        List<(string Name, DateTimeOffset LastWriteTime, byte[] Content)> entries = ReadZipEntries(vlog);

        CheckModule(entries);

        byte[] savedGameXz = entries.FirstOrDefault(e => e.Name == SavedGameEntry).Content
            ?? throw new N41VlogRepairException("This is not a Vassal log: it has no saved game inside.");
        byte[] savedGame = DecompressXz(savedGameXz);

        int repaired = CountOccurrences(savedGame, BrokenStack);
        if (repaired == 0)
        {
            return new N41VlogRepairResult(null, 0, 0);
        }

        int atOrigin = CountOccurrences(savedGame, BrokenStackAtOrigin);
        byte[] fixedSavedGame = Replace(savedGame, BrokenStack, FixedStack);
        byte[] fixedFile = WriteZip(entries, CompressSavedGame(fixedSavedGame));

        VerifyOutput(fixedFile, entries, fixedSavedGame);
        return new N41VlogRepairResult(fixedFile, repaired, atOrigin);
    }

    private static byte[] CompressSavedGame(byte[] savedGame) =>
        XzCompressor.Compress(savedGame, new XzCompressOptions
        {
            Preset = 6,
            Threads = 1,
            CheckType = XzCheckType.Crc64,
            DictionarySize = 4 * 1024 * 1024
        });

    private static List<(string Name, DateTimeOffset LastWriteTime, byte[] Content)> ReadZipEntries(byte[] vlog)
    {
        try
        {
            using ZipArchive zip = new(new MemoryStream(vlog, writable: false), ZipArchiveMode.Read);
            List<(string, DateTimeOffset, byte[])> entries = [];
            long total = 0;
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                total += entry.Length;
                if (entry.Length > MaxSavedGameBytes || total > MaxSavedGameBytes)
                {
                    throw new N41VlogRepairException("The file expands to more data than a Vassal log should hold.");
                }

                using Stream content = entry.Open();
                using MemoryStream copy = new((int)entry.Length);
                content.CopyTo(copy);
                entries.Add((entry.FullName, entry.LastWriteTime, copy.ToArray()));
            }
            return entries;
        }
        catch (InvalidDataException ex)
        {
            throw new N41VlogRepairException("This is not a Vassal log: the file is not a valid archive.", ex);
        }
    }

    private static void CheckModule(List<(string Name, DateTimeOffset LastWriteTime, byte[] Content)> entries)
    {
        byte[]? moduleData = entries.FirstOrDefault(e => e.Name == ModuleDataEntry).Content;
        string? name = null;
        if (moduleData is not null)
        {
            try
            {
                using MemoryStream stream = new(moduleData, writable: false);
                name = XDocument.Load(stream).Root?.Element("name")?.Value.Trim();
            }
            catch (System.Xml.XmlException)
            {
                // Reported below as a missing module name.
            }
        }

        if (name is null)
        {
            throw new N41VlogRepairException("This is not a Vassal log: it does not say which module it belongs to.");
        }
        if (name != ModuleName)
        {
            throw new N41VlogRepairException($"This log is from the module \"{name}\", not \"{ModuleName}\". It was not changed.");
        }
    }

    private static byte[] DecompressXz(byte[] xz)
    {
        if (!xz.AsSpan().StartsWith(XzMagic))
        {
            throw new N41VlogRepairException(
                "This log uses an older Vassal save format (not the one written by Vassal 3.7 and later), which this tool does not support. It was not changed.");
        }

        try
        {
            using XZStream stream = new(new MemoryStream(xz, writable: false));
            using MemoryStream output = new();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > MaxSavedGameBytes)
                {
                    throw new N41VlogRepairException("The file expands to more data than a Vassal log should hold.");
                }
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        catch (Exception ex) when (ex is not N41VlogRepairException)
        {
            throw new N41VlogRepairException("The saved game inside the log is damaged and cannot be read.", ex);
        }
    }

    private static byte[] WriteZip(List<(string Name, DateTimeOffset LastWriteTime, byte[] Content)> entries, byte[] fixedSavedGameXz)
    {
        using MemoryStream output = new();
        using (ZipArchive zip = new(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, DateTimeOffset lastWriteTime, byte[] content) in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = lastWriteTime;
                using Stream stream = entry.Open();
                stream.Write(name == SavedGameEntry ? fixedSavedGameXz : content);
            }
        }
        return output.ToArray();
    }

    /// <summary>Re-reads the output, so a fixed file is only offered if it decodes to exactly what was intended.</summary>
    private static void VerifyOutput(byte[] fixedFile, List<(string Name, DateTimeOffset LastWriteTime, byte[] Content)> original, byte[] fixedSavedGame)
    {
        List<(string Name, DateTimeOffset LastWriteTime, byte[] Content)> written = ReadZipEntries(fixedFile);
        bool same = written.Count == original.Count;
        for (int i = 0; same && i < written.Count; i++)
        {
            byte[] expected = original[i].Name == SavedGameEntry ? fixedSavedGame : original[i].Content;
            byte[] actual = written[i].Name == SavedGameEntry ? DecompressXz(written[i].Content) : written[i].Content;
            same = written[i].Name == original[i].Name && actual.AsSpan().SequenceEqual(expected);
        }

        if (!same)
        {
            throw new InvalidOperationException("The repaired log did not read back as expected; no file was produced.");
        }
    }

    private static int CountOccurrences(ReadOnlySpan<byte> data, ReadOnlySpan<byte> pattern)
    {
        int count = 0;
        int index;
        while ((index = data.IndexOf(pattern)) >= 0)
        {
            count++;
            data = data[(index + pattern.Length)..];
        }
        return count;
    }

    private static byte[] Replace(ReadOnlySpan<byte> data, ReadOnlySpan<byte> pattern, ReadOnlySpan<byte> replacement)
    {
        using MemoryStream output = new(data.Length + 64);
        int index;
        while ((index = data.IndexOf(pattern)) >= 0)
        {
            output.Write(data[..index]);
            output.Write(replacement);
            data = data[(index + pattern.Length)..];
        }
        output.Write(data);
        return output.ToArray();
    }
}
