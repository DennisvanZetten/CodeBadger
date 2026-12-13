using Foundation;
using UIKit;

namespace CodeBadger;

/// <summary>Exports an existing temporary file through the native Save dialog.</summary>
internal static class MacCatalystExportPicker
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<bool> SaveAsync(string sourcePath)
    {
        await Gate.WaitAsync();
        try
        {
            return await MainThread.InvokeOnMainThreadAsync(async () =>
            {
                var window = Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView as UIWindow;
                var presenter = window?.RootViewController;
                if (presenter is null)
                    throw new InvalidOperationException("The native save dialog is unavailable.");
                while (presenter.PresentedViewController is { } presented)
                    presenter = presented;

                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var url = NSUrl.FromFilename(sourcePath);
                using var picker = new UIDocumentPickerViewController([url], true);
                using var pickerDelegate = new ExportPickerDelegate(completion);
                picker.Delegate = pickerDelegate;
                presenter.PresentViewController(picker, true, null);
                return await completion.Task;
            });
        }
        finally
        {
            Gate.Release();
        }
    }

    private sealed class ExportPickerDelegate(TaskCompletionSource<bool> completion) : UIDocumentPickerDelegate
    {
        public override void DidPickDocument(UIDocumentPickerViewController controller, NSUrl[] urls) =>
            completion.TrySetResult(urls.Length > 0);

        public override void WasCancelled(UIDocumentPickerViewController controller) => completion.TrySetResult(false);
    }
}
