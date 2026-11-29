using System.Net;
using System.Text;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Infrastructure.Translation;

/// <summary>One URL policy for settings validation, probes and real requests.</summary>
public static class ChatCompletionsEndpoint
{
    public static string NormalizeApiKey(string? apiKey)
    {
        var key = (apiKey ?? "").Trim();
        if (key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) key = key[7..].Trim();
        return key;
    }

    internal static void ValidateApiKey(string apiKey, TranslationProviderKind provider, Uri endpoint,
        (TranslationProviderKind Provider, Uri Endpoint)? storedScope = null)
    {
        if (apiKey.Length == 0)
            throw TranslationException.ConfigurationRequired("缺少此服务的 API Key，请打开设置填写");
        if (apiKey.Any(c => c is < '!' or > '~'))
            throw TranslationException.ConfigurationRequired("API Key 格式无效，请检查设置");
        if (storedScope is { } scope && (scope.Provider != provider ||
            !StringComparer.Ordinal.Equals(scope.Endpoint.AbsoluteUri, endpoint.AbsoluteUri)))
            throw TranslationException.ConfigurationRequired("当前翻译服务地址已更改，请重新填写 API Key");
    }

    public static Uri ForRequest(string? address, bool authenticated)
    {
        Uri endpoint;
        try { endpoint = Normalize(address); }
        catch (ArgumentException) { throw TranslationException.ConfigurationRequired("请填写有效的翻译服务地址"); }

        if (endpoint.Scheme == Uri.UriSchemeHttp)
        {
            if (authenticated)
                throw TranslationException.ConfigurationRequired("携带 API Key 的翻译服务必须使用 HTTPS");
            if (!IsLocalAddress(endpoint))
                throw TranslationException.ConfigurationRequired("远程翻译服务必须使用 HTTPS");
        }

        return endpoint;
    }

    public static Uri Normalize(string? address)
    {
        var value = (address ?? "").Trim();
        if (value.Length == 0 || value.Any(char.IsControl)) throw InvalidAddress();
        bool hasScheme = value.Contains("://", StringComparison.Ordinal);
        if (!Uri.TryCreate(hasScheme ? value : "https://" + value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host) || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0 || value.Contains('#', StringComparison.Ordinal))
            throw InvalidAddress();
        if (!string.Equals(value, WithoutQueryCredentials(value), StringComparison.Ordinal))
            throw new ArgumentException("请将凭据填写在独立的 API Key 栏中，API 地址不能包含凭据查询参数。", nameof(address));

        // Reparse instead of changing UriBuilder.Scheme: that would retain HTTPS's implicit 443.
        // Reparsing preserves an explicit :443 while assigning HTTP's default port to bare hosts.
        if (!hasScheme && IsLoopback(uri.Host)) uri = new Uri("http://" + value, UriKind.Absolute);
        var builder = new UriBuilder(uri);
        if (uri.HostNameType == UriHostNameType.Dns) builder.Host = uri.IdnHost;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            path += "/chat/completions";
        builder.Path = path;
        return builder.Uri;
    }

    /// <summary>Removes legacy credential fields without changing other routing parameters.</summary>
    internal static string WithoutQueryCredentials(string address)
    {
        int queryStart = address.IndexOf('?');
        int fragmentStart = address.IndexOf('#');
        if (queryStart < 0 || (fragmentStart >= 0 && fragmentStart < queryStart)) return address;

        int queryEnd = fragmentStart >= 0 ? fragmentStart : address.Length;
        var retained = new StringBuilder();
        int fieldStart = queryStart + 1;
        char separator = '?';
        bool removed = false;
        for (int i = fieldStart; i <= queryEnd; i++)
        {
            if (i < queryEnd && address[i] is not ('&' or ';')) continue;

            var field = address.AsSpan(fieldStart, i - fieldStart);
            int equals = field.IndexOf('=');
            if (IsCredentialField(equals < 0 ? field : field[..equals]))
            {
                removed = true;
            }
            else if (!field.IsEmpty)
            {
                retained.Append(retained.Length == 0 ? '?' : separator).Append(field);
            }

            if (i < queryEnd) separator = address[i];
            fieldStart = i + 1;
        }

        return removed ? address[..queryStart] + retained.ToString() + address[queryEnd..] : address;
    }

    private static bool IsCredentialField(ReadOnlySpan<char> escapedName)
    {
        if (escapedName.IsEmpty) return false;
        var name = Uri.UnescapeDataString(escapedName.ToString());
        // Match both provider forms and spelling variants such as api_key and API-Key.
        var normalized = new string(name.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        return normalized is "key" or "apikey" or "xapikey" or "clientapikey" or "subscriptionkey" or "ocpapimsubscriptionkey"
            or "auth" or "authorization" or "authkey" or "authtoken" or "bearer" or "token" or "accesstoken"
            or "refreshtoken" or "idtoken" or "sessiontoken" or "clienttoken" or "jwt"
            or "credential" or "credentials" or "password" or "passwd" or "secret" or "secretkey" or "clientsecret"
            or "sig" or "signature" or "xamzsignature" or "xamzcredential" or "xamzsecuritytoken"
            or "xgoogsignature" or "xgoogcredential";
    }

    private static bool IsLoopback(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));

    private static bool IsLocalAddress(Uri address)
    {
        if (IsLoopback(address.Host))
            return true;
        if (!IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;

        var bytes = ip.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
               (bytes[0] == 192 && bytes[1] == 168) || (bytes[0] == 169 && bytes[1] == 254);
    }

    private static ArgumentException InvalidAddress()
        => new("API 地址须为有效 HTTP(S) 地址，且不能包含用户名、密码或片段标识。", "address");
}
