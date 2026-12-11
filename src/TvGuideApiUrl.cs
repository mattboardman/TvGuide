#nullable enable

using System;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.TvGuide;

internal static class TvGuideApiUrl
{
    public static string GetPublicBaseUrl(
        IServerApplicationHost appHost,
        IHttpContextAccessor httpContextAccessor)
    {
        var request = httpContextAccessor.HttpContext?.Request;
        var apiUrl = request is null
            ? appHost.GetSmartApiUrl(string.Empty)
            : appHost.GetSmartApiUrl(request);

        return RestorePublicHttpsScheme(apiUrl, request).TrimEnd('/');
    }

    private static string RestorePublicHttpsScheme(string apiUrl, HttpRequest? request)
    {
        if (request is null
            || !Uri.TryCreate(apiUrl, UriKind.Absolute, out var apiUri)
            || string.Equals(apiUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(apiUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !HasPublicHttpsEvidence(request, apiUri.Host))
        {
            return apiUrl;
        }

        var builder = new UriBuilder(apiUri)
        {
            Scheme = Uri.UriSchemeHttps,
        };

        // UriBuilder otherwise carries an implicit HTTP port across a scheme
        // change. Explicit non-default ports remain intact.
        if (apiUri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        return builder.Uri.AbsoluteUri;
    }

    private static bool HasPublicHttpsEvidence(HttpRequest request, string publicHost)
    {
        if (HasSameHostHttpsUrl(request.Headers.Origin.ToString(), publicHost)
            || HasSameHostHttpsUrl(request.Headers.Referer.ToString(), publicHost))
        {
            return true;
        }

        // Forwarded scheme headers are meaningful only when Jellyfin selected
        // the request's host. Do not override an explicitly configured URL for
        // some other published host.
        if (!string.Equals(request.Host.Host, publicHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (request.IsHttps)
        {
            return true;
        }

        var forwardedProto = request.Headers["X-Forwarded-Proto"].ToString();
        var firstForwardedProto = forwardedProto.Split(',', 2, StringSplitOptions.TrimEntries)[0];
        if (string.Equals(firstForwardedProto, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var forwarded = request.Headers["Forwarded"].ToString();
        var firstForwardedElement = forwarded.Split(',', 2, StringSplitOptions.TrimEntries)[0];
        foreach (var parameter in firstForwardedElement.Split(';', StringSplitOptions.TrimEntries))
        {
            var pair = parameter.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length == 2
                && string.Equals(pair[0], "proto", StringComparison.OrdinalIgnoreCase)
                && string.Equals(
                    pair[1].Trim('"'),
                    Uri.UriSchemeHttps,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasSameHostHttpsUrl(string value, string publicHost)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Host, publicHost, StringComparison.OrdinalIgnoreCase);
}
