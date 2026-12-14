using System.Net.Http.Headers;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web;

/// <summary>Attaches the API JWT stored in the authenticated Blazor circuit cookie.</summary>
public sealed class CourierApiAuthorizationHandler(AuthenticationStateProvider authenticationStateProvider) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var authenticationState = await authenticationStateProvider.GetAuthenticationStateAsync();
        var user = authenticationState.User;

        if (user.Identity?.IsAuthenticated != true)
        {
            throw new InvalidOperationException(
                "The Web user is not authenticated. Sign in again before calling the Courier API.");
        }

        var token = user.FindFirst("courier_api_token")?.Value;
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException(
                "The API access token is missing from the sign-in cookie. Sign out and sign in again. " +
                "If the issue continues, clear the CourierTracking authentication cookie and verify that Web and API use the same Jwt:SigningKey, Jwt:Issuer, and Jwt:Audience settings.");
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }
}
