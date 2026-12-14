using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages.Admin.Settings;

public partial class NotificationSettings
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private static readonly (string Code, string Label)[] Channels = [("", "All"), ("Email", "Email"), ("Sms", "SMS")];

    private NotificationTemplatesDto? data;
    private List<NotificationOptOutDto> optOuts = [];
    private ApiProblem? problem, editProblem, optProblem;
    private string channel = "";
    private bool busy, editOpen, previewing;

    private NotificationTemplateDto? editing;
    private string subject = "", body = "";
    private bool active;
    private PreviewTemplateDto? preview;

    private string optChannel = "Email", optAddress = "", optReason = "";

    private IEnumerable<NotificationTemplateDto> Visible => data is null ? [] : data.Templates.Where(t => channel == "" || t.Channel == channel);

    protected override async Task OnInitializedAsync()
    {
        try
        {
            data = await Api.GetNotificationTemplatesAsync();
            optOuts = await Api.GetOptOutsAsync();
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private void OpenTemplate(NotificationTemplateDto t)
    {
        editing = t;
        subject = t.Subject ?? "";
        body = t.Body;
        active = t.IsActive;
        preview = null;
        editProblem = null;
        editOpen = true;
    }

    private void Insert(string placeholder)
    {
        body = body.TrimEnd() + " {{" + placeholder + "}}";
        preview = null;
    }

    private async Task PreviewAsync()
    {
        if (editing is null || previewing) return;
        previewing = true;
        try
        {
            preview = await Api.PreviewNotificationTemplateAsync(new PreviewTemplateRequest(editing.Channel, editing.Channel == "Email" ? subject : null, body, editing.Event));
            editProblem = null;
        }
        catch (Exception ex) { editProblem = ApiProblem.From(ex); }
        finally { previewing = false; }
    }

    private async Task SaveTemplateAsync()
    {
        if (busy || editing is null) return;
        busy = true;
        editProblem = null;
        try
        {
            await Api.SaveNotificationTemplateAsync(editing.Id, new SaveNotificationTemplateRequest(editing.Channel == "Email" ? subject.Trim() : null, body.Trim(), active, editing.RowVersion));
            data = await Api.GetNotificationTemplatesAsync();
            editOpen = false;
            Toasts.Success("Template saved. Messages queued from now on use it.");
        }
        catch (Exception ex) { editProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private async Task AddOptOutAsync()
    {
        if (busy || string.IsNullOrWhiteSpace(optAddress)) return;
        busy = true;
        optProblem = null;
        try
        {
            await Api.AddOptOutAsync(new CreateOptOutRequest(optChannel, optAddress.Trim(), string.IsNullOrWhiteSpace(optReason) ? null : optReason.Trim()));
            optOuts = await Api.GetOptOutsAsync();
            optAddress = optReason = "";
            Toasts.Success("Opt-out added.");
        }
        catch (Exception ex) { optProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private async Task RemoveOptOutAsync(NotificationOptOutDto o)
    {
        if (busy) return;
        busy = true;
        optProblem = null;
        try
        {
            await Api.RemoveOptOutAsync(o.Id);
            optOuts.Remove(o);
            Toasts.Success($"{o.Address} will receive updates again.");
        }
        catch (Exception ex) { optProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string Clip(string text) => text.Length <= 90 ? text : text[..90] + "…";
}
