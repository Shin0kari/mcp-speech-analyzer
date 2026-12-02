using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace SpeechAnalyzer.Core;

internal sealed record SubmittedPage(string? Text, string? Failure)
{
    private const int MaxBytes = 48 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
        AutomaticDecompression = DecompressionMethods.All
    });

    internal static bool TryGetAddress(string instruction, out Uri? address)
    {
        var match = Regex.Match(instruction, @"(?<!\S)https?://[^\s<>""«»]+", RegexOptions.IgnoreCase);
        return Uri.TryCreate(match.Value, UriKind.Absolute, out address) &&
            address.Scheme is "http" or "https" && address.UserInfo.Length == 0;
    }

    internal static async Task<SubmittedPage> ReadAsync(Uri address, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await Client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                return new(null, $"Не удалось открыть страницу: HTTP {(int)response.StatusCode}.");
            var type = response.Content.Headers.ContentType;
            if (type?.MediaType is not ("text/html" or "text/plain" or "application/xhtml+xml"))
                return new(null, "Не удалось прочитать страницу: формат ответа не поддерживается.");
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            byte[] bytes = new byte[MaxBytes + 1];
            int count = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token);
            if (count > MaxBytes) return new(null, "Не удалось прочитать страницу: превышен предел размера.");
            var encoding = type.CharSet is { Length: > 0 } charset ? Encoding.GetEncoding(charset.Trim('"')) : Encoding.UTF8;
            string text = encoding.GetString(bytes, 0, count);
            if (type.MediaType != "text/plain")
            {
                text = Regex.Replace(text, @"<(script|style)\b[^>]*>.*?</\1\s*>", " ",
                    RegexOptions.IgnoreCase | RegexOptions.Singleline, TimeSpan.FromMilliseconds(250));
                text = WebUtility.HtmlDecode(Regex.Replace(text, "<[^>]+>", " ", RegexOptions.NonBacktracking));
            }
            text = Regex.Replace(text, @"\s+", " ").Trim();
            return text.Length == 0 ? new(null, "На странице нет доступного текста.") : new(text[..Math.Min(text.Length, 12000)], null);
        }
        catch (Exception error) when (!cancellation.IsCancellationRequested && error is HttpRequestException or
            IOException or OperationCanceledException or ArgumentException or RegexMatchTimeoutException)
        {
            return new(null, "Не удалось получить текст страницы по указанному адресу.");
        }
    }
}
