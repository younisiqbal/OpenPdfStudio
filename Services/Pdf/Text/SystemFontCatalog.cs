using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace OpenPdfStudio.Services.Pdf.Text;

/// <summary>
/// Installed fonts that may be embedded in a PDF. Faces with the OS/2 restricted-license bit are omitted.
/// </summary>
public static class SystemFontCatalog
{
    private const ushort FsTypeRestricted = 0x0002;
    private static readonly object Gate = new();
    private static List<string>? _families;
    private static Dictionary<string, FaceFiles>? _faces;

    /// <summary>Sorted family names that have at least one embeddable TrueType or OpenType file.</summary>
    public static IReadOnlyList<string> Families()
    {
        Ensure();
        return _families!;
    }

    /// <summary>
    /// Path to the best matching face file, or null. <paramref name="usedFallback"/> is true when bold or
    /// italic was requested but only the regular file was available.
    /// </summary>
    public static string? FindFile(string family, bool bold, bool italic, out bool usedFallback)
    {
        usedFallback = false;
        Ensure();
        if (!_faces!.TryGetValue(family, out var files))
            return null;

        if (bold && italic && files.BoldItalic is { } bi)
            return bi;
        if (bold && !italic && files.Bold is { } b)
            return b;
        if (!bold && italic && files.Italic is { } i)
            return i;
        if (!bold && !italic && files.Regular is { } r)
            return r;

        usedFallback = bold || italic;
        return files.Regular ?? files.Bold ?? files.Italic ?? files.BoldItalic;
    }

    private static void Ensure()
    {
        lock (Gate)
        {
            if (_families is not null)
                return;

            var faces = new Dictionary<string, FaceFiles>(StringComparer.OrdinalIgnoreCase);
            foreach (var (family, style, path) in ReadRegistryFaces())
            {
                if (!IsEmbeddable(path))
                    continue;
                if (!faces.TryGetValue(family, out var files))
                {
                    files = new FaceFiles();
                    faces[family] = files;
                }

                switch (style)
                {
                    case FaceStyle.BoldItalic:
                        files.BoldItalic ??= path;
                        break;
                    case FaceStyle.Bold:
                        files.Bold ??= path;
                        break;
                    case FaceStyle.Italic:
                        files.Italic ??= path;
                        break;
                    default:
                        files.Regular ??= path;
                        break;
                }
            }

            // Keep families that have a usable regular (or any) face.
            _faces = faces
                .Where(kv => kv.Value.Regular is not null || kv.Value.Bold is not null
                             || kv.Value.Italic is not null || kv.Value.BoldItalic is not null)
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
            _families = _faces.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    private static IEnumerable<(string Family, FaceStyle Style, string Path)> ReadRegistryFaces()
    {
        if (!OperatingSystem.IsWindows())
            yield break;

        var dirs = FontDirectories().ToList();
        RegistryKey?[] roots =
        [
            Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts"),
            Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts")
        ];
        foreach (var root in roots)
        {
            if (root is null)
                continue;
            using (root)
            {
                foreach (var name in root.GetValueNames())
                {
                    if (root.GetValue(name) is not string file || string.IsNullOrWhiteSpace(file))
                        continue;
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
                        && !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var path = Path.IsPathRooted(file)
                        ? file
                        : dirs.Select(d => Path.Combine(d, file)).FirstOrDefault(File.Exists);
                    if (path is null || !File.Exists(path))
                        continue;

                    var label = name;
                    foreach (var suffix in new[] { " (TrueType)", " (OpenType)", " (All res)" })
                    {
                        if (label.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        {
                            label = label[..^suffix.Length];
                            break;
                        }
                    }

                    var (family, style) = SplitFace(label);
                    if (family.Length == 0)
                        continue;
                    yield return (family, style, path);
                }
            }
        }
    }

    private static IEnumerable<string> FontDirectories()
    {
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrEmpty(windir))
            yield return Path.Combine(windir, "Fonts");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
            yield return Path.Combine(local, "Microsoft", "Windows", "Fonts");
    }

    private static (string Family, FaceStyle Style) SplitFace(string label)
    {
        var style = FaceStyle.Regular;
        var family = label.Trim();
        if (Ends(ref family, " Bold Italic") || Ends(ref family, " BoldItalic"))
            style = FaceStyle.BoldItalic;
        else if (Ends(ref family, " Bold Oblique") || Ends(ref family, " BoldOblique"))
            style = FaceStyle.BoldItalic;
        else if (Ends(ref family, " Bold"))
            style = FaceStyle.Bold;
        else if (Ends(ref family, " Italic") || Ends(ref family, " Oblique"))
            style = FaceStyle.Italic;
        return (family.Trim(), style);
    }

    private static bool Ends(ref string value, string suffix)
    {
        if (!value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;
        value = value[..^suffix.Length];
        return true;
    }

    /// <summary>True when the OS/2 table allows embedding (restricted-license bit clear).</summary>
    public static bool IsEmbeddable(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var fsType = ReadFsType(stream);
            if (fsType is null)
                return true;
            return (fsType.Value & FsTypeRestricted) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static ushort? ReadFsType(Stream stream)
    {
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var scaler = ReadUInt32Be(reader);
        // TrueType collection: skip; PDFium LoadFont wants a single face file.
        if (scaler == 0x74746366) // 'ttcf'
            return FsTypeRestricted;
        if (scaler != 0x00010000 && scaler != 0x4F54544F) // OTTO
            return null;

        var numTables = ReadUInt16Be(reader);
        stream.Position += 6;
        uint os2Offset = 0, os2Length = 0;
        for (var i = 0; i < numTables; i++)
        {
            var tag = Encoding.ASCII.GetString(reader.ReadBytes(4));
            reader.ReadUInt32(); // checksum
            var offset = ReadUInt32Be(reader);
            var length = ReadUInt32Be(reader);
            if (tag == "OS/2")
            {
                os2Offset = offset;
                os2Length = length;
                break;
            }
        }

        if (os2Offset == 0 || os2Length < 10)
            return null;
        stream.Position = os2Offset + 8; // usWeightClass at 4, usWidthClass at 6, fsType at 8
        return ReadUInt16Be(reader);
    }

    private static uint ReadUInt32Be(BinaryReader reader)
    {
        var b = reader.ReadBytes(4);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(b);
        return BitConverter.ToUInt32(b, 0);
    }

    private static ushort ReadUInt16Be(BinaryReader reader)
    {
        var b = reader.ReadBytes(2);
        if (BitConverter.IsLittleEndian)
            Array.Reverse(b);
        return BitConverter.ToUInt16(b, 0);
    }

    private enum FaceStyle
    {
        Regular,
        Bold,
        Italic,
        BoldItalic
    }

    private sealed class FaceFiles
    {
        public string? Regular;
        public string? Bold;
        public string? Italic;
        public string? BoldItalic;
    }
}
