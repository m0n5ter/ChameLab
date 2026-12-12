using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace ChameLab.Plugins;

internal static partial class PluginSvgIcon
{
    private static readonly HashSet<string> Elements = new(StringComparer.Ordinal)
    {
        "svg", "g", "path", "rect", "circle", "ellipse", "line", "polyline", "polygon",
        "defs", "linearGradient", "radialGradient", "stop", "clipPath", "mask", "title", "desc",
    };

    public static void Validate(byte[] bytes)
    {
        if (bytes.Length is 0 or > PluginPackage.MaxIconBytes)
            throw new FormatException("Plugin SVG icons must be at most 128 KiB.");
        try
        {
            using var stream = new MemoryStream(bytes, false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                MaxCharactersInDocument = PluginPackage.MaxIconBytes,
            });
            var count = 0;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.ProcessingInstruction)
                    throw new FormatException("SVG icons cannot load processing instructions.");
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (++count > 1024 || reader.Depth > 32)
                    throw new FormatException("SVG icons exceed the element or nesting limit.");
                if (!Elements.Contains(reader.LocalName) || reader.NamespaceURI is not ("" or "http://www.w3.org/2000/svg"))
                    throw new FormatException("SVG icons support static vector shapes, groups, gradients, and clipping.");
                if (count == 1)
                {
                    if (reader.LocalName != "svg") throw new FormatException("SVG icons require an svg root.");
                    ValidateSize(reader);
                }
                while (reader.MoveToNextAttribute())
                {
                    if (reader.Prefix == "xmlns" || reader.Name == "xmlns") continue;
                    if (reader.NamespaceURI.Length > 0 || reader.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                        || reader.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))
                        throw new FormatException("SVG icons cannot contain event handlers or resource links.");
                    var value = LocalPaintReference().Replace(reader.Value, "");
                    if (value.Contains("url", StringComparison.OrdinalIgnoreCase) || value.Contains('\\') || value.Contains('@'))
                        throw new FormatException("SVG icons can reference only local paint and clipping definitions.");
                }
                reader.MoveToElement();
            }
            if (count == 0) throw new FormatException("SVG icons require an svg root.");
        }
        catch (XmlException ex) { throw new FormatException("Invalid plugin SVG icon.", ex); }
    }

    private static void ValidateSize(XmlReader reader)
    {
        var viewBox = reader.GetAttribute("viewBox");
        if (viewBox is not null)
        {
            var parts = viewBox.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4 || parts.Any(p => !double.TryParse(p, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v))
                || double.Parse(parts[2], CultureInfo.InvariantCulture) <= 0 || double.Parse(parts[3], CultureInfo.InvariantCulture) <= 0)
                throw new FormatException("SVG icons require a finite viewBox with positive dimensions.");
        }
        ValidateDimension(reader.GetAttribute("width"), viewBox is not null);
        ValidateDimension(reader.GetAttribute("height"), viewBox is not null);
    }

    private static void ValidateDimension(string? value, bool hasViewBox)
    {
        if (value is null && hasViewBox) return;
        if (value?.EndsWith("px", StringComparison.Ordinal) == true) value = value[..^2];
        if (!double.TryParse(value, CultureInfo.InvariantCulture, out var size) || !double.IsFinite(size) || size is <= 0 or > 512)
            throw new FormatException("SVG icons require dimensions up to 512 pixels or a viewBox.");
    }

    [GeneratedRegex("""url\s*\(\s*(['"]?)#[a-zA-Z_][\w.:-]*\1\s*\)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LocalPaintReference();
}
