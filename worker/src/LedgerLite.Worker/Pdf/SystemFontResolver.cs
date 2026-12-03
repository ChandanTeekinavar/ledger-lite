using PdfSharp.Fonts;

namespace LedgerLite.Worker.Pdf;

/// <summary>
/// PDFsharp's cross-platform ("Core") build does not find system fonts by itself on Linux.
/// This resolver loads a regular and a bold sans-serif TTF from PDF_FONT_DIR, or from the
/// usual system font directories. Container images must ship a font package, e.g.
/// Debian/Ubuntu: fonts-dejavu-core   Alpine: font-dejavu   Fedora/Arch: dejavu fonts.
/// </summary>
public sealed class SystemFontResolver : IFontResolver
{
    public const string Family = "LedgerLite Sans";

    private static readonly (string Regular, string Bold)[] Candidates =
    [
        ("DejaVuSans.ttf", "DejaVuSans-Bold.ttf"),
        ("LiberationSans-Regular.ttf", "LiberationSans-Bold.ttf"),
        ("NotoSans-Regular.ttf", "NotoSans-Bold.ttf"),
        ("FreeSans.ttf", "FreeSansBold.ttf"),
    ];

    private static readonly string[] DefaultDirs =
        ["/usr/share/fonts", "/usr/local/share/fonts", "/Library/Fonts", "/System/Library/Fonts", @"C:\Windows\Fonts"];

    private readonly byte[] _regular;
    private readonly byte[] _bold;

    public SystemFontResolver(string? fontDir = null)
    {
        var dirs = fontDir is null ? DefaultDirs : [fontDir];
        foreach (var (regular, bold) in Candidates)
        {
            var r = Find(dirs, regular);
            var b = Find(dirs, bold);
            if (r is null) continue;
            _regular = File.ReadAllBytes(r);
            _bold = b is null ? _regular : File.ReadAllBytes(b);
            FontFile = r;
            return;
        }
        throw new InvalidOperationException(
            $"No usable TTF font found in {string.Join(", ", dirs)}. Install fonts-dejavu-core (or set PDF_FONT_DIR).");
    }

    public string FontFile { get; } = "";

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
        new(bold ? "ll-bold" : "ll-regular");

    public byte[]? GetFont(string faceName) => faceName == "ll-bold" ? _bold : _regular;

    private static string? Find(IEnumerable<string> dirs, string file)
    {
        foreach (var dir in dirs.Where(Directory.Exists))
        {
            try
            {
                var hit = Directory.EnumerateFiles(dir, file, new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MatchCasing = MatchCasing.CaseInsensitive,
                }).FirstOrDefault();
                if (hit is not null) return hit;
            }
            catch (IOException)
            {
                // unreadable directory: try the next one
            }
        }
        return null;
    }
}
