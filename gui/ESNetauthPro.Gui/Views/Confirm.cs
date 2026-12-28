using Avalonia.Controls;

namespace ESNetauthPro.Gui.Views;

internal static class Confirm
{
    public static async Task<bool> AskAsync(Control source, string title, string reason, string action)
    {
        if (TopLevel.GetTopLevel(source) is not Window owner) return false;
        return await new ConfirmDialog(title, reason, action).ShowDialog<bool>(owner);
    }
}
