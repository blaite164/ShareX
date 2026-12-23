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

using System.Text.RegularExpressions;

namespace ShareX.Tools;

internal static partial class EndpointSecurityHelper
{
    [GeneratedRegex(@"sk-[A-Za-z0-9_\-]{12,}")]
    private static partial Regex OpenAIStyleKeyRegex();

    [GeneratedRegex(@"AIza[0-9A-Za-z_\-]{20,}")]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"AQ\.[A-Za-z0-9_\-]{16,}")]
    private static partial Regex GoogleAQKeyRegex();

    [GeneratedRegex(@"(Bearer|DeepL-Auth-Key)\s+[A-Za-z0-9_\-:.]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex AuthHeaderTokenRegex();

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
