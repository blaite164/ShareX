#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Microsoft.Win32;
using ShareX.HelpersLib;
using SkiaSharp;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ShareX.Tools;

public static partial class OCRTranslationService
{
    [GeneratedRegex(@"sk-[A-Za-z0-9_\-]{12,}")]
    private static partial Regex OpenAIStyleKeyRegex();

    [GeneratedRegex(@"AIza[0-9A-Za-z_\-]{20,}")]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"AQ\.[A-Za-z0-9_\-]{16,}")]
    private static partial Regex GoogleAQKeyRegex();

    [GeneratedRegex(@"(Bearer|DeepL-Auth-Key)\s+[A-Za-z0-9_\-:.]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeaderTokenRegex();

    public static string CreateGoogleLensHtmlFile(byte[] imageData)
    {
        if (imageData is not { Length: > 0 })
        {
            throw new InvalidOperationException(Localization.Strings.OCRWindow_No_image_loaded);
        }

        byte[] pngBytes = PrepareGoogleLensPng(imageData);
        string uiLang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName is { Length: > 0 } iso ? iso : "en";
        long timestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string b64 = Convert.ToBase64String(pngBytes);
        string buttonLabel = WebUtility.HtmlEncode(Localization.Strings.OCRWindow_Search_image_with_Google_Lens);
        string statusText = WebUtility.HtmlEncode("Google Lens...");

        string html = $$$"""
<!DOCTYPE html>
<html lang="{{{WebUtility.HtmlEncode(uiLang)}}}">
<head>
<meta charset="utf-8">
<meta name="referrer" content="no-referrer">
<title>Google Lens</title>
<style>
html,body{height:100%;margin:0;background:#1f1f1f;color:#e3e3e3;font:15px 'Segoe UI',system-ui,sans-serif}
body{display:flex;flex-direction:column;align-items:center;justify-content:center;gap:14px}
img{max-width:360px;max-height:220px;border-radius:14px}
button{font:inherit;padding:9px 20px;border:0;border-radius:20px;background:#a8c7fa;color:#062e6f;cursor:pointer}
</style>
</head>
<body>
<img id="p" alt="">
<div id="s">{{{statusText}}}</div>
<button id="b" hidden>{{{buttonLabel}}}</button>
<form id="f" method="POST" enctype="multipart/form-data" action="https://lens.google.com/v3/upload?hl={{{Uri.EscapeDataString(uiLang)}}}&amp;st={{{timestampMs}}}">
  <input type="file" name="encoded_image" id="i" hidden>
</form>
<script>
const data="{{{b64}}}";
document.getElementById('p').src='data:image/png;base64,'+data;
const button=document.getElementById('b');
function go(){try{
const bytes=Uint8Array.from(atob(data),c=>c.charCodeAt(0));
const transfer=new DataTransfer();
transfer.items.add(new File([bytes],'selection.png',{type:'image/png'}));
document.getElementById('i').files=transfer.files;
try{sessionStorage.setItem('sent','1');}catch(e){}
document.getElementById('f').submit();
}catch(e){button.hidden=false;}}
button.onclick=go;
let sent=false;try{sent=sessionStorage.getItem('sent')==='1';}catch(e){}
if(sent){document.getElementById('s').textContent='';button.hidden=false;}
else{setTimeout(()=>{button.hidden=false;},5000);go();}
</script>
</body>
</html>
""";

        string tempDir = Path.Combine(Path.GetTempPath(), "ShareX", "Lens");
        Directory.CreateDirectory(tempDir);
        CleanupOldLensFiles(tempDir);

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        string filePath = Path.Combine(tempDir, $"lens-{token}.html");
        File.WriteAllText(filePath, html, Encoding.UTF8);
        return filePath;
    }

    public static void OpenImageInGoogleLens(byte[] imageData)
    {
        string filePath = CreateGoogleLensHtmlFile(imageData);
        OpenLocalHtmlInBrowser(filePath);
    }

    private static void OpenLocalHtmlInBrowser(string filePath)
    {
        if (!string.IsNullOrWhiteSpace(HelpersOptions.BrowserPath) && File.Exists(HelpersOptions.BrowserPath))
        {
            ProcessStartInfo customPsi = new()
            {
                FileName = HelpersOptions.BrowserPath,
                UseShellExecute = false
            };
            customPsi.ArgumentList.Add(new Uri(filePath).AbsoluteUri);
            using Process? customProc = Process.Start(customPsi);
            return;
        }

        string? defaultBrowser = TryGetDefaultHttpsBrowserExecutable();
        if (!string.IsNullOrEmpty(defaultBrowser) && File.Exists(defaultBrowser))
        {
            ProcessStartInfo browserPsi = new()
            {
                FileName = defaultBrowser,
                UseShellExecute = false
            };
            browserPsi.ArgumentList.Add(new Uri(filePath).AbsoluteUri);
            using Process? browserProc = Process.Start(browserPsi);
            return;
        }

        ProcessStartInfo shellPsi = new()
        {
            FileName = filePath,
            UseShellExecute = true
        };
        using Process? shellProc = Process.Start(shellPsi);
    }

    private static string? TryGetDefaultHttpsBrowserExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            using RegistryKey? userChoice = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            string? progId = userChoice?.GetValue("ProgId") as string;
            if (string.IsNullOrWhiteSpace(progId))
            {
                return null;
            }

            using RegistryKey? commandKey = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            string? command = commandKey?.GetValue(null) as string;
            if (string.IsNullOrWhiteSpace(command))
            {
                return null;
            }

            return ExtractExecutableFromCommand(command);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractExecutableFromCommand(string command)
    {
        string trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (trimmed[0] == '"')
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1)
            {
                return Environment.ExpandEnvironmentVariables(trimmed[1..endQuote]);
            }
        }

        int space = trimmed.IndexOf(' ');
        string raw = space > 0 ? trimmed[..space] : trimmed;
        return Environment.ExpandEnvironmentVariables(raw);
    }

    private static void CleanupOldLensFiles(string tempDir)
    {
        try
        {
            DateTime cutoffUtc = DateTime.UtcNow.AddMinutes(-10);
            foreach (string existing in Directory.EnumerateFiles(tempDir, "lens-*.html"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(existing) < cutoffUtc)
                    {
                        File.Delete(existing);
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static byte[] PrepareGoogleLensPng(byte[] imageData)
    {
        try
        {
            using SKBitmap? decoded = SKBitmap.Decode(imageData);
            if (decoded != null && decoded.Width > 0 && decoded.Height > 0)
            {
                int targetW = decoded.Width;
                int targetH = decoded.Height;
                int maxDim = Math.Max(targetW, targetH);
                if (maxDim > 1000)
                {
                    float scale = 1000f / maxDim;
                    targetW = Math.Max(1, (int)Math.Round(targetW * scale));
                    targetH = Math.Max(1, (int)Math.Round(targetH * scale));
                }

                using SKBitmap surface = new(new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, SKAlphaType.Premul));
                using (SKCanvas canvas = new(surface))
                {
                    canvas.Clear(SKColors.White);
                    canvas.DrawBitmap(decoded, new SKRect(0, 0, targetW, targetH));
                }

                using SKData encoded = surface.Encode(SKEncodedImageFormat.Png, 100);
                if (encoded != null && encoded.Size > 0)
                {
                    return encoded.ToArray();
                }
            }
        }
        catch
        {
        }

        return imageData;
    }

    internal static string ValidateEndpointUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out Uri? uri) ||
            (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !(uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback)))
        {
            throw new InvalidOperationException(Localization.Strings.OCRWindow_Invalid_custom_API_URL);
        }

        return uri.AbsoluteUri;
    }

    internal static string RedactSecrets(string text, string? activeKey = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string scrubbed = text;
        if (!string.IsNullOrWhiteSpace(activeKey))
        {
            string trimmed = activeKey.Trim();
            if (trimmed.Length >= 4)
            {
                scrubbed = scrubbed.Replace(trimmed, "[REDACTED]", StringComparison.Ordinal);
                string escaped = Uri.EscapeDataString(trimmed);
                if (!string.Equals(escaped, trimmed, StringComparison.Ordinal))
                {
                    scrubbed = scrubbed.Replace(escaped, "[REDACTED]", StringComparison.Ordinal);
                }
            }
        }

        scrubbed = OpenAIStyleKeyRegex().Replace(scrubbed, "[REDACTED]");
        scrubbed = GoogleApiKeyRegex().Replace(scrubbed, "[REDACTED]");
        scrubbed = GoogleAQKeyRegex().Replace(scrubbed, "[REDACTED]");
        scrubbed = AuthHeaderTokenRegex().Replace(scrubbed, "$1 [REDACTED]");
        return scrubbed;
    }

}
