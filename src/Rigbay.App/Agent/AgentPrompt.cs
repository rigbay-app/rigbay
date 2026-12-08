using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rigbay.Abstractions;
using Rigbay.Core.Agent;

namespace Rigbay.App.Agent;

/// <summary>
/// The owner's question for one agent request (AG-DESIGN section 6): who asks (program, path, process id), every change in the order it runs
/// (what, the exact values or command line, the module's effect text, notes), and "Runs once, in this order, now. Nothing is remembered."
/// Approve names the number of changes; focus starts on Deny, so Enter alone never approves. It waits for the same one-at-a-time slot as the
/// module approval dialog. When the window cannot come forward (Windows keeps another program in front), one notification says an agent asks.
/// </summary>
sealed class AgentPrompt : IAgentPrompt
{
    static ContentDialog? _current;

    /// <summary>Self-test: answer without a dialog (null = ask the owner for real).</summary>
    public static bool? TestAnswer { get; set; }
    /// <summary>Self-test: the last request asked and how many were asked.</summary>
    public static AgentApproval? Last { get; private set; }
    public static int Asked { get; private set; }
    /// <summary>Notifications raised because the window could not come forward (self-test).</summary>
    public static int Notified { get; private set; }
    public static bool IsOpen => _current != null;

    public async Task<bool> AskAsync(AgentApproval approval, CancellationToken cancellationToken)
    {
        Last = approval;
        Asked++;
        var log = AppLog.For("agent");
        log.Info($"request {approval.RequestId} ({approval.Op}, {approval.Changes.Count} change(s)) from {approval.Caller.AuditText}: asking the owner");
        if (TestAnswer is { } canned) { log.Info("answered by the test harness: " + canned); return canned; }
        if (Host.Window == null || Host.Dq == null) return false;

        await ApprovalPrompt.OneAtATime.WaitAsync(cancellationToken);
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = cancellationToken.Register(() => { Host.Dq.TryEnqueue(() => _current?.Hide()); tcs.TrySetResult(false); });
            Host.Dq.TryEnqueue(async () =>
            {
                try
                {
                    bool inFront = GetForegroundWindow() == Host.Window.Hwnd;
                    Host.Window.ShowFromTray();
                    if (!inFront) _ = NotifyWhenBehindAsync();
                    var root = Host.Window.Content.XamlRoot;
                    if (root == null) { tcs.TrySetResult(false); return; }
                    var dialog = Build(approval, root);
                    while (!tcs.Task.IsCompleted)
                    {
                        try
                        {
                            _current = dialog;
                            var result = await dialog.ShowAsync();
                            _current = null;
                            tcs.TrySetResult(result == ContentDialogResult.Primary);
                        }
                        catch (Exception ex) when (ex is COMException or InvalidOperationException)
                        {
                            // another dialog of the window is open (only one ContentDialog at a time): ask again when it has closed
                            _current = null;
                            await Task.Delay(1000);
                        }
                    }
                }
                catch (Exception ex) { AppLog.Error("agent dialog failed", ex); tcs.TrySetResult(false); }
            });
            bool yes = await tcs.Task;
            log.Info($"request {approval.RequestId}: the owner {(yes ? "approved" : cancellationToken.IsCancellationRequested ? "was not asked any more (closed)" : "said no")}");
            return yes;
        }
        finally { ApprovalPrompt.OneAtATime.Release(); }
    }

    /// <summary>Closes an open agent dialog as "deny" (screenshots).</summary>
    public static void CancelOpen() => Host.Dq.TryEnqueue(() => _current?.Hide());

    /// <summary>D: the window was asked to come forward; when Windows kept another program in front, one notification tells the owner.</summary>
    static async Task NotifyWhenBehindAsync()
    {
        await Task.Delay(400);
        if (GetForegroundWindow() == Host.Window.Hwnd) return;
        Notified++;
        Host.Toast.Show(Host.T("agent.notify-title"), Host.T("agent.notify-body"));
    }

    static ContentDialog Build(AgentApproval approval, XamlRoot root)
    {
        int n = approval.Changes.Count;
        var body = new StackPanel { Spacing = 8, MaxWidth = 480 };
        var caller = approval.Caller;
        body.Children.Add(Ui.Text(Host.F("agent.from", caller.Name, caller.ProcessId), weight: Microsoft.UI.Text.FontWeights.SemiBold, wrap: true));
        if (caller.Path.Length > 0) body.Children.Add(Ui.Text(caller.Path, "RbSecondaryCaption", wrap: true));
        int i = 0;
        foreach (var change in approval.Changes)
        {
            i++;
            var item = new StackPanel { Spacing = 2, Margin = new Thickness(0, 6, 0, 0) };
            item.Children.Add(Ui.Text(n > 1 ? $"{i}. {change.Title}" : change.Title, weight: Microsoft.UI.Text.FontWeights.SemiBold, wrap: true));
            if (change.Command is { Length: > 0 } command) item.Children.Add(Ui.Text(command, wrap: true).With(t => t.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas")));
            if (change.From is not null || change.To is not null)
                item.Children.Add(Ui.Text(change.To is null ? Host.F("agent.now", change.From ?? "") : Host.F("agent.from-to", change.From ?? "", change.To), wrap: true));
            if (change.EffectText is { Length: > 0 } effect) item.Children.Add(Ui.Text(effect, wrap: true));
            foreach (var note in change.Notes) item.Children.Add(Ui.Text(note, "RbSecondaryCaption", wrap: true));
            body.Children.Add(item);
        }
        body.Children.Add(Ui.Text(Host.T("agent.caption"), "RbSecondaryCaption", wrap: true).With(t => t.Margin = new Thickness(0, 6, 0, 0)));
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = n == 1 ? Host.T("agent.title-one") : Host.F("agent.title-many", n),
            Content = new ScrollViewer { MaxHeight = 440, Content = body },
            PrimaryButtonText = n == 1 ? Host.T("agent.approve-one") : Host.F("agent.approve-many", n),
            CloseButtonText = Host.T("agent.deny"),
            RequestedTheme = ((FrameworkElement)Host.Window.Content).ActualTheme,
        };
        Dialogs.Confirm(dialog);   // accent on Approve, no default button, focus on Deny
        return dialog;
    }

    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
}
