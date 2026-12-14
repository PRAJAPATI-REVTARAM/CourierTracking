using System.Text;
using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using QRCoder;

namespace CourierTracking.Web.Components.Pages.Account;

public partial class AccountSecurity
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "required")] public string? RequiredQuery { get; set; }
    [SupplyParameterFromQuery(Name = "recovery")] public string? RecoveryQuery { get; set; }

    private enum ManageAction { Regenerate, Disable }

    private MfaStatusDto? status;
    private MfaSetupDto? setup;
    private MarkupString qrSvg;
    private List<string>? recoveryCodes;
    private ApiProblem? problem;
    private string code = "";
    private bool busy, justEnabled;
    private ManageAction manageAction;

    protected override async Task OnInitializedAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        try { status = await Api.GetMyMfaAsync(); problem = null; }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private async Task BeginAsync()
    {
        busy = true;
        try
        {
            setup = await Api.BeginMfaSetupAsync();
            qrSvg = new MarkupString(QrSvg(setup.AuthenticatorUri));
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private async Task EnableAsync()
    {
        busy = true;
        try
        {
            recoveryCodes = (await Api.EnableMfaAsync(new MfaCodeRequest(code))).Codes;
            justEnabled = true;
            setup = null;
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { busy = false; code = ""; }
    }

    private async Task SubmitManageAsync()
    {
        busy = true;
        try
        {
            if (manageAction == ManageAction.Regenerate)
            {
                recoveryCodes = (await Api.RegenerateRecoveryCodesAsync(new MfaCodeRequest(code))).Codes;
                justEnabled = false;
            }
            else
            {
                await Api.DisableMfaAsync(new MfaCodeRequest(code));
                Toasts.Success("Two-step verification is off. Sign in again to continue.");
                await LoadAsync();
            }
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { busy = false; code = ""; }
    }

    private async Task DoneWithCodes()
    {
        recoveryCodes = null;
        await LoadAsync();
    }

    private async Task DownloadCodesAsync()
    {
        if (recoveryCodes is null) return;
        var text = "CourierTracking recovery codes. Each works once.\r\n\r\n" + string.Join("\r\n", recoveryCodes) + "\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        using var reference = new DotNetStreamReference(stream);
        await JS.InvokeVoidAsync("ctPortal.download", "couriertracking-recovery-codes.txt", "text/plain", reference);
    }

    /// <summary>The otpauth:// URI as an SVG QR code, generated on the server: the secret never goes to a third-party service.</summary>
    internal static string QrSvg(string uri)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(5, "#000000", "#ffffff", drawQuietZones: true);
    }
}
