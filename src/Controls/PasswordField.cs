using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace ForkCode.Controls;

/// <summary>Boşken ipucu gösteren ve ekran okuyucu adı taşıyan şifre alanı.</summary>
public static class PasswordField
{
    public static Grid Create(PasswordBox box, string hintText)
    {
        AutomationProperties.SetName(box, hintText);
        var hint = new TextBlock
        {
            Text = hintText,
            FontSize = 13,
            Margin = new Thickness(11, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Subtle");
        var field = new Grid();
        field.Children.Add(box);
        field.Children.Add(hint);

        void Refresh() => hint.Visibility = box.Password.Length == 0 && !box.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;
        box.PasswordChanged += (_, _) => Refresh();
        box.GotKeyboardFocus += (_, _) => Refresh();
        box.LostKeyboardFocus += (_, _) => box.Dispatcher.BeginInvoke(() => Refresh());
        Refresh();
        return field;
    }
}
