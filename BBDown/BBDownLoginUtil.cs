using QRCoder;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using static BBDown.BBDownUtil;
using static BBDown.Core.Logger;
using System.Text;
using System.Text.Json;
using BBDown.Core;
using BBDown.Core.Util;

namespace BBDown;

internal static class BBDownLoginUtil
{
    private const string LoginUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private static readonly HashSet<string> IgnoredLoginQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ticket", "gourl", "first_domain", "Expires", "url", "callback", "navhide", "from", "qrcode_key"
    };
    private static readonly string[] PreferredCookieOrder =
    [
        "SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid"
    ];

    public static async Task<string> GetLoginStatusAsync(string qrcodeKey)
    {
        string queryUrl = $"https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key={qrcodeKey}&source=main-fe-header";
        var result = await GetLoginHttpAsync(queryUrl);
        return result.Body;
    }

    public static async Task LoginWEB()
    {
        try
        {
            Log("获取登录地址...");
            string loginUrl = "https://passport.bilibili.com/x/passport-login/web/qrcode/generate?source=main-fe-header";
            using var generateDoc = JsonDocument.Parse(await HTTPUtil.GetWebSourceAsync(loginUrl));
            var generateData = generateDoc.RootElement.GetProperty("data");
            string url = generateData.GetProperty("url").ToString();
            string qrcodeKey = generateData.TryGetProperty("qrcode_key", out var keyElement)
                ? keyElement.ToString()
                : GetQueryString("qrcode_key", url);
            if (string.IsNullOrEmpty(qrcodeKey))
                throw new Exception("未能获取二维码登录密钥");

            bool flag = false;
            Log("生成二维码...");
            QRCodeGenerator qrGenerator = new();
            QRCodeData qrCodeData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
            PngByteQRCode pngByteCode = new(qrCodeData);
            await File.WriteAllBytesAsync("qrcode.png", pngByteCode.GetGraphic(7));
            Log("生成二维码成功: qrcode.png, 请打开并扫描, 或扫描打印的二维码");
            var consoleQRCode = new ConsoleQRCode(qrCodeData);
            consoleQRCode.GetGraphic();

            while (true)
            {
                await Task.Delay(1000);
                var poll = await PollLoginStatusAsync(qrcodeKey);
                using var pollDoc = JsonDocument.Parse(poll.Body);
                var pollData = pollDoc.RootElement.GetProperty("data");
                int code = pollData.GetProperty("code").GetInt32();
                if (code == 86038)
                {
                    LogColor("二维码已过期, 请重新执行登录指令.");
                    break;
                }
                else if (code == 86101) //等待扫码
                {
                    continue;
                }
                else if (code == 86090) //等待确认
                {
                    if (!flag)
                    {
                        Log("扫码成功, 请确认...");
                        flag = !flag;
                    }
                }
                else
                {
                    string successUrl = pollData.TryGetProperty("url", out var urlElement) ? urlElement.ToString() : "";
                    string cookie = await ResolveWebLoginCookieAsync(successUrl, poll.Cookies);
                    string sessdata = GetCookieValue(cookie, "SESSDATA");
                    if (string.IsNullOrEmpty(sessdata))
                        throw new Exception("扫码已确认, 但未能获取SESSDATA, 请重新执行登录指令");

                    Log("登录成功: SESSDATA=" + sessdata);
                    await File.WriteAllTextAsync(Path.Combine(Program.APP_DIR, "BBDown.data"), cookie);
                    File.Delete("qrcode.png");

                    Config.COOKIE = cookie;
                    if (!await CheckLogin(cookie))
                        LogWarn("登录cookie已保存, 但账号状态校验未通过, 请稍后重试或重新登录");
                    break;
                }
            }
        }
        catch (Exception e) { LogError(e.Message); }
    }

    public static async Task LoginTV()
    {
        try
        {
            string loginUrl = "https://passport.snm0516.aisee.tv/x/passport-tv-login/qrcode/auth_code";
            string pollUrl = "https://passport.bilibili.com/x/passport-tv-login/qrcode/poll";
            var parms = GetTVLoginParms();
            Log("获取登录地址...");
            byte[] responseArray = await (await HTTPUtil.AppHttpClient.PostAsync(loginUrl, new FormUrlEncodedContent(parms.ToDictionary()))).Content.ReadAsByteArrayAsync();
            string web = Encoding.UTF8.GetString(responseArray);
            string url = JsonDocument.Parse(web).RootElement.GetProperty("data").GetProperty("url").ToString();
            string authCode = JsonDocument.Parse(web).RootElement.GetProperty("data").GetProperty("auth_code").ToString();
            Log("生成二维码...");
            QRCodeGenerator qrGenerator = new();
            QRCodeData qrCodeData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
            PngByteQRCode pngByteCode = new(qrCodeData);
            await File.WriteAllBytesAsync("qrcode.png", pngByteCode.GetGraphic(7));
            Log("生成二维码成功: qrcode.png, 请打开并扫描, 或扫描打印的二维码");
            var consoleQRCode = new ConsoleQRCode(qrCodeData);
            consoleQRCode.GetGraphic();
            parms.Set("auth_code", authCode);
            parms.Set("ts", GetTimeStamp(true));
            parms.Remove("sign");
            parms.Add("sign", GetSign(ToQueryString(parms)));
            while (true)
            {
                await Task.Delay(1000);
                responseArray = await (await HTTPUtil.AppHttpClient.PostAsync(pollUrl, new FormUrlEncodedContent(parms.ToDictionary()))).Content.ReadAsByteArrayAsync();
                web = Encoding.UTF8.GetString(responseArray);
                string code = JsonDocument.Parse(web).RootElement.GetProperty("code").ToString();
                if (code == "86038")
                {
                    LogColor("二维码已过期, 请重新执行登录指令.");
                    break;
                }
                else if (code == "86039") //等待扫码
                {
                    continue;
                }
                else
                {
                    string cc = JsonDocument.Parse(web).RootElement.GetProperty("data").GetProperty("access_token").ToString();
                    Log("登录成功: AccessToken=" + cc);
                    //导出cookie
                    await File.WriteAllTextAsync(Path.Combine(Program.APP_DIR, "BBDownTV.data"), "access_token=" + cc);
                    File.Delete("qrcode.png");
                    break;
                }
            }
        }
        catch (Exception e) { LogError(e.Message); }
    }

    private static async Task<(string Body, Dictionary<string, string> Cookies)> PollLoginStatusAsync(string qrcodeKey)
    {
        string queryUrl = $"https://passport.bilibili.com/x/passport-login/web/qrcode/poll?qrcode_key={qrcodeKey}&source=main-fe-header";
        var result = await GetLoginHttpAsync(queryUrl);
        return (result.Body, result.Cookies);
    }

    private static async Task<string> ResolveWebLoginCookieAsync(string successUrl, Dictionary<string, string> pollCookies)
    {
        var cookies = new Dictionary<string, string>(pollCookies, StringComparer.OrdinalIgnoreCase);
        MergeQueryCookies(successUrl, cookies);

        if (string.IsNullOrEmpty(GetCookieValue(cookies, "SESSDATA")) && !string.IsNullOrEmpty(successUrl))
        {
            Log("正在换取登录会话...");
            await CollectCookiesFromUrlAsync(successUrl, cookies);
        }

        if (string.IsNullOrEmpty(GetCookieValue(cookies, "SESSDATA")))
        {
            string ticket = GetUrlQueryValue(successUrl, "ticket");
            string gourl = GetUrlQueryValue(successUrl, "gourl");
            if (!string.IsNullOrEmpty(ticket))
            {
                string encodedGoUrl = Uri.EscapeDataString(string.IsNullOrEmpty(gourl) ? "https://www.bilibili.com" : Uri.UnescapeDataString(gourl));
                string[] fallbackUrls =
                [
                    $"https://passport.biligame.com/x/passport-login/web/crossDomain?ticket={Uri.EscapeDataString(ticket)}&gourl={encodedGoUrl}",
                    $"https://passport.bilibili.com/x/passport-login/web/crossDomain?ticket={Uri.EscapeDataString(ticket)}&gourl={encodedGoUrl}",
                    $"https://passport.biligame.com/crossDomain?ticket={Uri.EscapeDataString(ticket)}&gourl={encodedGoUrl}"
                ];
                foreach (string fallbackUrl in fallbackUrls)
                {
                    if (string.Equals(fallbackUrl, successUrl, StringComparison.OrdinalIgnoreCase))
                        continue;
                    await CollectCookiesFromUrlAsync(fallbackUrl, cookies);
                    if (!string.IsNullOrEmpty(GetCookieValue(cookies, "SESSDATA")))
                        break;
                }
            }
        }

        return FormatCookieString(cookies);
    }

    private static async Task CollectCookiesFromUrlAsync(string url, Dictionary<string, string> cookies)
    {
        try
        {
            var result = await GetLoginHttpAsync(url, cookies, followRedirects: true);
            MergeCookies(cookies, result.Cookies);
            MergeQueryCookies(result.FinalUrl, cookies);

            if (string.IsNullOrEmpty(GetCookieValue(cookies, "SESSDATA")) && !string.IsNullOrEmpty(result.Body))
            {
                foreach (string ssoUrl in ExtractSsoUrls(result.Body))
                {
                    var ssoResult = await GetLoginHttpAsync(ssoUrl, cookies, followRedirects: true);
                    MergeCookies(cookies, ssoResult.Cookies);
                    if (!string.IsNullOrEmpty(GetCookieValue(cookies, "SESSDATA")))
                        break;
                }
            }
        }
        catch (Exception e)
        {
            LogWarn($"换取登录会话失败: {e.Message}");
        }
    }

    private static async Task<(string Body, Dictionary<string, string> Cookies, string FinalUrl)> GetLoginHttpAsync(
        string url,
        Dictionary<string, string>? cookies = null,
        bool followRedirects = false)
    {
        var collected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (cookies != null)
            MergeCookies(collected, cookies);

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };

        string currentUrl = url;
        string body = "";
        for (int hop = 0; hop < 12; hop++)
        {
            if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var currentUri) || !IsAllowedLoginHost(currentUri))
                throw new Exception("登录跳转地址无效");

            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            request.Headers.TryAddWithoutValidation("User-Agent", LoginUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,application/json,application/xhtml+xml;q=0.9,*/*;q=0.8");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate");
            request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
            if (collected.Count > 0)
                request.Headers.TryAddWithoutValidation("Cookie", FormatCookieString(collected));

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            MergeSetCookieHeaders(response, collected);
            body = await response.Content.ReadAsStringAsync();

            if (!followRedirects || !IsRedirect(response.StatusCode) || response.Headers.Location == null)
                return (body, collected, currentUri.ToString());

            currentUrl = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location.ToString()
                : new Uri(currentUri, response.Headers.Location).ToString();
        }

        throw new Exception("登录跳转次数过多");
    }

    private static void MergeSetCookieHeaders(HttpResponseMessage response, Dictionary<string, string> cookies)
    {
        if (!TryGetSetCookieHeaders(response, out var headers))
            return;

        foreach (string header in headers)
        {
            string pair = header.Split(';', 2)[0];
            int idx = pair.IndexOf('=');
            if (idx <= 0) continue;
            string name = pair[..idx].Trim();
            string value = pair[(idx + 1)..].Trim();
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value)) continue;
            if (IsExpiredSetCookie(header)) continue;
            cookies[name] = value;
        }
    }

    private static bool TryGetSetCookieHeaders(HttpResponseMessage response, out IEnumerable<string> headers)
    {
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            headers = values;
            return true;
        }
        if (response.Headers.NonValidated.TryGetValues("Set-Cookie", out var rawValues))
        {
            headers = rawValues;
            return true;
        }
        headers = [];
        return false;
    }

    private static bool IsExpiredSetCookie(string header)
    {
        foreach (string part in header.Split(';').Skip(1))
        {
            string item = part.Trim();
            if (item.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(item["Max-Age=".Length..], out int maxAge)
                && maxAge <= 0)
                return true;
        }
        return false;
    }

    private static void MergeQueryCookies(string url, Dictionary<string, string> cookies)
    {
        if (string.IsNullOrEmpty(url) || !url.Contains('?'))
            return;
        if (!string.IsNullOrEmpty(GetUrlQueryValue(url, "ticket")) && string.IsNullOrEmpty(GetUrlQueryValue(url, "SESSDATA")))
            return;

        string query = url[(url.IndexOf('?') + 1)..];
        int fragment = query.IndexOf('#');
        if (fragment >= 0) query = query[..fragment];

        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = part.IndexOf('=');
            if (idx <= 0) continue;
            string name = Uri.UnescapeDataString(part[..idx]);
            string value = part[(idx + 1)..];
            if (IgnoredLoginQueryKeys.Contains(name) || string.IsNullOrEmpty(value))
                continue;
            cookies[name] = value;
        }
    }

    private static IEnumerable<string> ExtractSsoUrls(string body)
    {
        var urls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(body, @"https?://[^""'\s<>]+"))
        {
            string candidate = match.Value.Replace("\\u0026", "&").Replace("&amp;", "&");
            if (!candidate.Contains("sso", StringComparison.OrdinalIgnoreCase))
                continue;
            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && IsAllowedLoginHost(uri))
                urls.Add(candidate);
        }
        return urls;
    }

    private static void MergeCookies(Dictionary<string, string> target, Dictionary<string, string> source)
    {
        foreach (var pair in source)
        {
            if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                target[pair.Key] = pair.Value;
        }
    }

    private static string FormatCookieString(Dictionary<string, string> cookies)
    {
        var ordered = new List<string>();
        var remaining = new Dictionary<string, string>(cookies, StringComparer.OrdinalIgnoreCase);
        foreach (string name in PreferredCookieOrder)
        {
            if (remaining.Remove(name, out var value) && !string.IsNullOrEmpty(value))
                ordered.Add($"{name}={value.Replace(",", "%2C")}");
        }
        foreach (var pair in remaining)
        {
            if (IgnoredLoginQueryKeys.Contains(pair.Key) || string.IsNullOrEmpty(pair.Value))
                continue;
            ordered.Add($"{pair.Key}={pair.Value.Replace(",", "%2C")}");
        }
        return string.Join(";", ordered);
    }

    private static string GetCookieValue(string cookie, string name) => GetCookieValue(
        cookie.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim().Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.OrdinalIgnoreCase),
        name);

    private static string GetCookieValue(Dictionary<string, string> cookies, string name)
        => cookies.TryGetValue(name, out var value) ? value : "";

    private static bool IsRedirect(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static string GetUrlQueryValue(string url, string name)
    {
        if (string.IsNullOrEmpty(url) || !url.Contains('?'))
            return "";
        string query = url[(url.IndexOf('?') + 1)..];
        int fragment = query.IndexOf('#');
        if (fragment >= 0) query = query[..fragment];
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = part.IndexOf('=');
            if (idx <= 0) continue;
            if (Uri.UnescapeDataString(part[..idx]).Equals(name, StringComparison.OrdinalIgnoreCase))
                return part[(idx + 1)..];
        }
        return "";
    }

    private static bool IsAllowedLoginHost(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return false;
        string host = uri.Host;
        string[] allowed =
        [
            "bilibili.com", "biligame.com", "bilibili.cn", "hdslb.com", "biliapi.net", "acg.tv", "b23.tv", "bigfun.cn", "bigfunapp.cn"
        ];
        return allowed.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }
}
