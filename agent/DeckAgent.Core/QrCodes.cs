using System.Text;
using QRCoder;

namespace DeckAgent.Core;

/// <summary>QR codes for pairing and for getting the app. What is in them is never logged.</summary>
public static class QrCodes
{
    /// <summary>Read by the app (PairLink in the Android core). The code is the one-time pairing code.</summary>
    public static string PairLink(IEnumerable<string> hosts, int port, string code) =>
        $"deskpanel://pair?h={string.Join(',', hosts.Take(6))}&p={port}&c={code}";

    /// <summary>A picture to put into an img element.</summary>
    public static string Image(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix; // with the quiet zone around it
        var path = new StringBuilder();
        for (var y = 0; y < rows.Count; y++)
            for (var x = 0; x < rows.Count; x++)
                if (rows[y][x]) path.Append($"M{x} {y}h1v1h-1z");
        var svg = $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {rows.Count} {rows.Count}' shape-rendering='crispEdges'>"
            + $"<rect width='100%' height='100%' fill='#fff'/><path fill='#000' d='{path}'/></svg>";
        return "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));
    }
}
