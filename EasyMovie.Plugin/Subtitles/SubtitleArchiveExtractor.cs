using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Subtitles;
using Microsoft.Extensions.Logging;

namespace EasyMovie.Plugin.Subtitles;

public sealed class SubtitleArchiveExtractor : IDisposable
{
    private const int MaxRedirects = 5;
    private const int MaxArchiveBytes = 5 * 1024 * 1024; // 5 MB

    private readonly ILogger<SubtitleArchiveExtractor> _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    static SubtitleArchiveExtractor()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public SubtitleArchiveExtractor(ILogger<SubtitleArchiveExtractor> logger, HttpClient? httpClient = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<SubtitleResponse?> DownloadAndExtractAsync(
        Uri initialUri,
        string language,
        string? preferredHint = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(initialUri);

        var bytes = await DownloadFollowingRedirectsAsync(initialUri, cancellationToken).ConfigureAwait(false);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        if (bytes.Length > MaxArchiveBytes)
        {
            _logger.LogWarning("Subtitle payload exceeded max size ({Size} bytes) for {Uri}", bytes.Length, SanitizeUri(initialUri));
            return null;
        }

        byte[] srtBytes;
        if (IsZipPayload(bytes))
        {
            var extracted = ExtractBestSrtFromZip(bytes, preferredHint);
            if (extracted is null)
            {
                _logger.LogWarning("No .srt entry found inside zip archive from {Uri}", SanitizeUri(initialUri));
                return null;
            }

            srtBytes = extracted;
        }
        else
        {
            srtBytes = bytes;
        }

        var normalizedText = DecodeToUtf8String(srtBytes);
        var utf8Stream = new MemoryStream(Encoding.UTF8.GetBytes(normalizedText));

        return new SubtitleResponse
        {
            Format = "srt",
            Language = language,
            Stream = utf8Stream
        };
    }

    private async Task<byte[]?> DownloadFollowingRedirectsAsync(Uri startUri, CancellationToken cancellationToken)
    {
        var currentUri = startUri;

        for (var i = 0; i <= MaxRedirects; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode))
            {
                var location = response.Headers.Location;
                if (location is null)
                {
                    _logger.LogWarning("Redirect ({Status}) missing Location header from {Uri}", (int)response.StatusCode, SanitizeUri(currentUri));
                    return null;
                }

                // Safely resolve relative URIs against the current response URI
                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Subtitle download returned HTTP {Status} for {Uri}", (int)response.StatusCode, SanitizeUri(currentUri));
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        _logger.LogWarning("Subtitle download exceeded max redirects ({Max}) starting at {Uri}", MaxRedirects, SanitizeUri(startUri));
        return null;
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsZipPayload(byte[] data) =>
        data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B && (data[2] == 0x03 || data[2] == 0x05 || data[2] == 0x07);

    private static byte[]? ExtractBestSrtFromZip(byte[] zipBytes, string? preferredHint)
    {
        using var ms = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        var srtEntries = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name) && e.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (srtEntries.Count == 0)
        {
            return null;
        }

        ZipArchiveEntry chosen = srtEntries[0];
        if (!string.IsNullOrWhiteSpace(preferredHint) && srtEntries.Count > 1)
        {
            var hint = preferredHint.Trim();
            var matched = srtEntries.FirstOrDefault(e => e.Name.Contains(hint, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                chosen = matched;
            }
        }

        using var entryStream = chosen.Open();
        using var output = new MemoryStream();
        entryStream.CopyTo(output);
        return output.ToArray();
    }

    internal static string DecodeToUtf8String(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        try
        {
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    public static string SanitizeUri(Uri uri)
    {
        return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
