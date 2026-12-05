using System.Reflection;
using System.Runtime.Loader;
using System.Security;

namespace Rigbay.Sunshine;

/// <summary>
/// The Connect form: a user name box, a masked password box and a Connect button, in one custom row. The page model has no password row, and a text row would show the password
/// in clear on screen while it is typed, so the form is built from the host's own WinUI types. The module references no UI framework (Rigbay.Abstractions rule 2): the types are
/// looked up by name in the host's assemblies, the markup is static text without code-behind, and the one event it needs (the button's click) is attached through reflection. Everything
/// the click handler does is inside a try/catch (an exception in a raw UI callback ends the whole process) and the password box is emptied before anything else happens.
/// </summary>
internal sealed class ConnectForm
{
    private readonly Func<string, string, Task> _submit;
    private readonly Action<Action> _runOnUi;
    private object? _userBox, _passwordBox, _button;

    private ConnectForm(Func<string, string, Task> submit, Action<Action> runOnUi)
    {
        _submit = submit;
        _runOnUi = runOnUi;
    }

    /// <summary>The control, or null when the host has no WinUI (a test, a console host).</summary>
    public static object? Create(Func<string, string, Task> submit, Action<Action> runOnUi, Func<string, string> text)
    {
        var reader = FindType("Microsoft.UI.Xaml.Markup.XamlReader");
        var load = reader?.GetMethod("Load", new[] { typeof(string) });
        if (load is null) return null;

        string E(string key) => SecurityElement.Escape(text(key)) ?? "";
        string userLabel = E("form.user"), passwordLabel = E("form.password"), connectLabel = E("form.connect");
        string xaml = $"""
            <StackPanel xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Spacing="8" MinWidth="280" MaxWidth="420" HorizontalAlignment="Left">
              <TextBox x:Name="UserBox" Header="{userLabel}" AutomationProperties.AutomationId="sunshine-user" />
              <PasswordBox x:Name="PasswordBox" Header="{passwordLabel}" AutomationProperties.AutomationId="sunshine-password" />
              <Button x:Name="ConnectButton" Content="{connectLabel}" AutomationProperties.AutomationId="sunshine-connect" />
            </StackPanel>
            """;
        var root = load.Invoke(null, new object[] { xaml });
        if (root is null) return null;
        var form = new ConnectForm(submit, runOnUi);
        var find = root.GetType().GetMethod("FindName", new[] { typeof(string) });
        form._userBox = find?.Invoke(root, new object[] { "UserBox" });
        form._passwordBox = find?.Invoke(root, new object[] { "PasswordBox" });
        form._button = find?.Invoke(root, new object[] { "ConnectButton" });
        if (form._userBox is null || form._passwordBox is null || form._button is null) return null;

        var click = form._button.GetType().GetEvent("Click");
        if (click?.EventHandlerType is null) return null;
        // The handler is (object, object): a delegate may take a base type of the event's argument types (parameter contravariance).
        var handler = Delegate.CreateDelegate(click.EventHandlerType, form, typeof(ConnectForm).GetMethod(nameof(OnClick), BindingFlags.Public | BindingFlags.Instance)!);
        click.AddEventHandler(form._button, handler);
        return root;
    }

    /// <summary>The button's click, on the UI thread. Never throws.</summary>
    public void OnClick(object? sender, object? args)
    {
        try
        {
            string user = Get(_userBox, "Text");
            string password = Get(_passwordBox, "Password");
            Set(_passwordBox, "Password", "");   // the box is empty again before the check starts
            Set(_button, "IsEnabled", false);
            _ = Task.Run(async () =>
            {
                try { await _submit(user, password).ConfigureAwait(false); }
                catch (Exception) { /* the module reports its own failures; nothing may escape a pool thread */ }
                finally { try { _runOnUi(() => Set(_button, "IsEnabled", true)); } catch (Exception) { } }
            });
        }
        catch (Exception)
        {
            try { Set(_button, "IsEnabled", true); } catch (Exception) { }
        }
    }

    private static string Get(object? target, string property) => target?.GetType().GetProperty(property)?.GetValue(target) as string ?? "";

    private static void Set(object? target, string property, object value) => target?.GetType().GetProperty(property)?.SetValue(target, value);

    /// <summary>Looks the type up in the host's default context first (the module has no copy of WinUI), by name only.</summary>
    internal static Type? FindType(string fullName)
    {
        var t = Type.GetType(fullName + ", Microsoft.WinUI", throwOnError: false);
        if (t is not null) return t;
        foreach (var assembly in AssemblyLoadContext.Default.Assemblies)
        {
            if (!assembly.GetName().Name!.StartsWith("Microsoft.WinUI", StringComparison.Ordinal)) continue;
            t = assembly.GetType(fullName, throwOnError: false);
            if (t is not null) return t;
        }
        return null;
    }
}
