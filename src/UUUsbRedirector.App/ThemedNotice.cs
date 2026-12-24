using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
namespace UUUsbRedirector.App;

internal static class ThemedNotice
{
    private static bool _showing;
    private static SolidColorBrush Brush(string color) => (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
    public static bool Show(Window owner, string title, string message, bool confirm, string confirmLabel = "Stop sharing", bool destructive = true)
    {
        if (_showing) return false;
        _showing = true;
        try
        {
            var dialog = new Window
            {
                Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                AllowsTransparency = true, Background = Brushes.Transparent,
                Width = 396, SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
                Title = title, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
                Foreground = Brushes.White
            };
            var root = new Border { CornerRadius = new CornerRadius(17), Background = Brush("#FA20252F"), BorderBrush = Brush("#526573"), BorderThickness = new Thickness(1), Padding = new Thickness(22), Opacity = 0, RenderTransformOrigin = new Point(.5,.5) };
            var scale = new ScaleTransform(.97,.97); root.RenderTransform = scale;
            var stack = new StackPanel(); root.Child = stack; dialog.Content = root;
            var icon = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Left, Background = Brush(confirm ? "#304D9CF4" : "#38D68C65"), Margin = new Thickness(0,0,0,12) };
            icon.Child = new TextBlock { Text = confirm ? "?" : "!", FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = Brush(confirm ? "#A9CEFF" : "#FFD0AB"), HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(icon);
            stack.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,8) });
            var body = new TextBlock { Text = message, Foreground = Brush("#C5CDD9"), FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Top };
            stack.Children.Add(new ScrollViewer { Content = body, MaxHeight = 215, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,20,0,0) };
            stack.Children.Add(buttons);
            if (confirm)
            {
                var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84, Margin = new Thickness(0,0,8,0) }; buttons.Children.Add(cancel);
                var stop = new Button { Content = confirmLabel, MinWidth = 112 };
                if (destructive) { stop.Background = Brush("#55B75050"); stop.BorderBrush = Brush("#66F08080"); }
                else stop.Style = (Style)Application.Current.FindResource("PrimaryButton");
                stop.Click += (_,_) => dialog.DialogResult = true; buttons.Children.Add(stop);
                dialog.Loaded += (_,_) => cancel.Focus();
            }
            else
            {
                var copy = new Button { Content = "Copy details", MinWidth = 100, Margin = new Thickness(0,0,8,0) }; copy.Click += (_,_) => { try { Clipboard.SetText(message); copy.Content = "Copied"; } catch (System.Runtime.InteropServices.COMException) {} }; buttons.Children.Add(copy);
                var close = new Button { Content = "Dismiss", MinWidth = 92, IsDefault = true, IsCancel = true, Style = (Style)Application.Current.FindResource("PrimaryButton") }; buttons.Children.Add(close);
                dialog.Loaded += (_,_) => close.Focus();
            }
            dialog.Loaded += (_,_) => {
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                root.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(145)));
                scale.BeginAnimation(ScaleTransform.ScaleXProperty,new DoubleAnimation(.97,1,TimeSpan.FromMilliseconds(200)){ EasingFunction = ease });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty,new DoubleAnimation(.97,1,TimeSpan.FromMilliseconds(200)){ EasingFunction = ease });
            };
            return dialog.ShowDialog() == true;
        }
        finally { _showing = false; }
    }
}