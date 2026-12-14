namespace CourierTracking.Web.Services;

public enum ToastKind { Success, Error, Info }

public sealed record Toast(Guid Id, ToastKind Kind, string Message);

/// <summary>Per-circuit toast queue rendered by <c>ToastHost</c> in the workspace layout.</summary>
public sealed class ToastService
{
    private readonly List<Toast> toasts = [];
    public IReadOnlyList<Toast> Items => toasts;
    public event Action? Changed;

    public void Success(string message) => Add(ToastKind.Success, message);
    public void Error(string message) => Add(ToastKind.Error, message);
    public void Info(string message) => Add(ToastKind.Info, message);

    public void Dismiss(Guid id)
    {
        if (toasts.RemoveAll(t => t.Id == id) > 0) Changed?.Invoke();
    }

    private void Add(ToastKind kind, string message)
    {
        var toast = new Toast(Guid.NewGuid(), kind, message);
        toasts.Add(toast);
        if (toasts.Count > 4) toasts.RemoveAt(0);
        Changed?.Invoke();
        _ = DismissLaterAsync(toast.Id, kind == ToastKind.Error ? 8000 : 4500);
    }

    private async Task DismissLaterAsync(Guid id, int milliseconds)
    {
        await Task.Delay(milliseconds);
        Dismiss(id);
    }
}
