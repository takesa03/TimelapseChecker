using System;
using System.Collections.Generic;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TimelapseChecker.App;

/// <summary>
/// MessageBox.Show の代わり（Windows 標準のメッセージボックスはダークモードにならないため）。
/// 引数と戻り値は MessageBox.Show と同じ形。標準と同じく、Ctrl+C で本文をコピーでき、
/// アイコンに合わせてシステムの音を鳴らし、「はい／いいえ」は Esc や × では閉じない。
/// </summary>
public static class DarkMessageBox
{
    public static MessageBoxResult Show(string text, string caption, MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None)
        => Show(null, text, caption, buttons, image, defaultResult);

    public static MessageBoxResult Show(Window? owner, string text, string caption, MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None, MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        // 持ち主の指定が無ければ、いま操作中のウィンドウを持ち主にする
        owner ??= Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        var dialog = new DarkMessageWindow(text, caption, buttons, image, defaultResult);
        // 表示前のウィンドウは持ち主にできない
        if (owner != null && owner.IsLoaded && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
        }
        dialog.ShowDialog();
        return dialog.Result;
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);

    /// <summary>タイトルバーをダークにする（SourceInitialized 以降に呼ぶ）。</summary>
    public static void ApplyDarkTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        int on = 1;
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref on, sizeof(int));
        }
    }

    private sealed class DarkMessageWindow : Window
    {
        private readonly string text, caption;
        private readonly MessageBoxImage image;
        private MessageBoxResult? chosen;

        /// <summary>Esc や × で閉じたときの結果。null なら、ボタンを選ぶまで閉じない。</summary>
        private readonly MessageBoxResult? escapeResult;

        public MessageBoxResult Result => chosen ?? escapeResult ?? MessageBoxResult.None;

        public DarkMessageWindow(string text, string caption, MessageBoxButton buttons, MessageBoxImage image, MessageBoxResult defaultResult)
        {
            this.text = text;
            this.caption = caption;
            this.image = image;
            Title = caption;
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            UseLayoutRounding = true;
            // App.xaml の Window スタイルは派生クラスに適用されないため、直接指定する
            SetResourceReference(BackgroundProperty, "BackgroundBrush");
            SetResourceReference(ForegroundProperty, "TextPrimaryBrush");

            var list = buttons switch
            {
                MessageBoxButton.OKCancel => new[] { ("OK", MessageBoxResult.OK), ("キャンセル", MessageBoxResult.Cancel) },
                MessageBoxButton.YesNo => new[] { ("はい(_Y)", MessageBoxResult.Yes), ("いいえ(_N)", MessageBoxResult.No) },
                MessageBoxButton.YesNoCancel => new[] { ("はい(_Y)", MessageBoxResult.Yes), ("いいえ(_N)", MessageBoxResult.No), ("キャンセル", MessageBoxResult.Cancel) },
                _ => new[] { ("OK", MessageBoxResult.OK) },
            };
            escapeResult = buttons switch
            {
                MessageBoxButton.OK => MessageBoxResult.OK,
                MessageBoxButton.YesNo => null,
                _ => MessageBoxResult.Cancel,
            };

            // 本文（アイコン + 文）。長い文（例外の内容など）は折り返し、高さを超えたらスクロールする
            var body = new DockPanel { Margin = new Thickness(18, 18, 22, 16) };
            var icon = CreateIcon(image);
            if (icon != null)
            {
                DockPanel.SetDock(icon, Dock.Left);
                body.Children.Add(icon);
            }
            var message = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 520, FontSize = 13 };
            body.Children.Add(new ScrollViewer
            {
                Content = message,
                MaxHeight = 420,
                MinWidth = 200,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false,
            });

            // ボタン（右寄せ）
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var style = CreateButtonStyle();
            var made = new List<(Button Button, MessageBoxResult Result)>();
            foreach (var (label, result) in list)
            {
                var button = new Button
                {
                    // 共通のボタンテンプレートはアクセスキー（_Y）を解釈しないため、AccessText で表示する
                    Content = new AccessText { Text = label },
                    // 読み上げや UI Automation には、記号を除いた名前を見せる
                    Style = style,
                    MinWidth = 96,
                    MinHeight = 28,
                    Margin = new Thickness(8, 0, 0, 0),
                    IsCancel = result == escapeResult,
                };
                System.Windows.Automation.AutomationProperties.SetName(button, label.Replace("_", ""));
                button.Click += (_, _) => { chosen = result; Close(); };
                bar.Children.Add(button);
                made.Add((button, result));
            }
            var def = made.FirstOrDefault(m => m.Result == defaultResult).Button ?? made[0].Button;
            def.IsDefault = true;

            var barArea = new Border { Child = bar, Padding = new Thickness(12, 10, 12, 10) };
            barArea.SetResourceReference(Border.BackgroundProperty, "PanelBrush");

            var root = new StackPanel { MinWidth = 300 };
            root.Children.Add(body);
            root.Children.Add(barArea);
            Content = root;

            Loaded += (_, _) => def.Focus();
            ContentRendered += (_, _) => PlaySound();
            PreviewKeyDown += OnPreviewKeyDown;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyDarkTitleBar(this);
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (chosen == null && escapeResult == null) e.Cancel = true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
            // 標準のメッセージボックスと同じ形でコピーする
            const string line = "---------------------------\r\n";
            try
            {
                Clipboard.SetText(line + caption + "\r\n" + line + text.ReplaceLineEndings("\r\n") + "\r\n" + line);
            }
            catch (ExternalException)
            {
                // クリップボードを他のアプリが使用中のときは、何もしない
            }
            e.Handled = true;
        }

        private static Style CreateButtonStyle()
        {
            var baseStyle = Application.Current?.TryFindResource(typeof(Button)) as Style;
            var style = new Style(typeof(Button), baseStyle);
            // フォーカス中（Enter で押されるボタン）を、アクセント色の枠で示す
            var focused = new Trigger { Property = IsKeyboardFocusedProperty, Value = true };
            focused.Setters.Add(new Setter(BorderBrushProperty, new DynamicResourceExtension("AccentHoverBrush")));
            style.Triggers.Add(focused);
            style.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(2)));
            style.Setters.Add(new Setter(FocusVisualStyleProperty, null));
            return style;
        }

        private static FrameworkElement? CreateIcon(MessageBoxImage image)
        {
            // Error/Hand/Stop、Warning/Exclamation、Information/Asterisk は、それぞれ同じ値
            (string Glyph, Color Color, bool Triangle)? spec = image switch
            {
                MessageBoxImage.Error => ("×", Color.FromRgb(0xC6, 0x28, 0x28), false),
                MessageBoxImage.Warning => ("!", Color.FromRgb(0xF2, 0xB1, 0x1B), true),
                MessageBoxImage.Question => ("?", Color.FromRgb(0x0E, 0x63, 0x9C), false),
                MessageBoxImage.Information => ("i", Color.FromRgb(0x0E, 0x63, 0x9C), false),
                _ => null,
            };
            if (spec is not { } s) return null;

            var grid = new Grid { Width = 34, Height = 34, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
            var fill = new SolidColorBrush(s.Color);
            grid.Children.Add(s.Triangle
                ? new Polygon { Points = new PointCollection { new(17, 1), new(34, 32), new(0, 32) }, Fill = fill }
                : new Ellipse { Fill = fill });
            grid.Children.Add(new TextBlock
            {
                Text = s.Glyph,
                FontSize = 21,
                FontWeight = FontWeights.Bold,
                Foreground = s.Triangle ? Brushes.Black : Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, s.Triangle ? 7 : -2, 0, 0),
            });
            return grid;
        }

        private void PlaySound()
        {
            var sound = image switch
            {
                MessageBoxImage.Error => SystemSounds.Hand,
                MessageBoxImage.Warning => SystemSounds.Exclamation,
                MessageBoxImage.Question => SystemSounds.Question,
                MessageBoxImage.Information => SystemSounds.Asterisk,
                _ => SystemSounds.Beep,
            };
            sound.Play();
        }
    }
}
