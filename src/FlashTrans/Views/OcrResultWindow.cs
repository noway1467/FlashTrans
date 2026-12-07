using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FlashTrans.Services;

namespace FlashTrans.Views;

/// <summary>
/// 识别结果。识别难免有错字（小字号、花底色、竖排都会掉准确率），
/// 所以不直接把字扔进剪贴板，而是摆在一个能改的框里，
/// 改完再挑复制还是翻译。
/// </summary>
public sealed partial class OcrResultWindow : Window
{
    /// <summary>用户改完之后要复制。参数是框里当时的内容。</summary>
    public event Action<string>? Copy;
    /// <summary>用户改完之后要翻译。</summary>
    public event Action<string>? Translate;
    /// <summary>用户点击设置按钮。</summary>
    public event Action? OpenSettings;

    readonly TextBox _box = null!;
    readonly TextBlock _head = null!;
    readonly Button _copyBtn = null!;
    readonly Button _translateBtn = null!;
    readonly bool _isOverlayMode;
    bool _loading;
    bool _closed;
    double _lastNormalWidth;
    double _lastNormalHeight;

    public OcrResultWindow(string text)
    {
        Title = "识别结果";
        MinWidth = 360;
        MinHeight = 220;
        Width = SettingsService.Instance.Current.OcrResultWidth;
        Height = SettingsService.Instance.Current.OcrResultHeight;
        _lastNormalWidth = Width;
        _lastNormalHeight = Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        SetResourceReference(BackgroundProperty, "Bg");
        ThemeService.AttachDwmTitleBar(this);

        _box = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            // 全局那个 TextBox 样式把内容竖向居中——单行输入框该那样，
            // 这个框有好几行，居中的话字浮在框中间，上面下面各空一块。
            VerticalContentAlignment = VerticalAlignment.Top,
            FontSize = 14,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(14, 10, 14, 0),
        };

        var head = _head = UiKit.Text(Count(text), 12.5, "TextDim");
        head.Margin = new Thickness(15, 10, 14, 0);
        // 改了字数要跟着变，不然那行数字跟框里的内容对不上
        _box.TextChanged += (_, _) => { if (!_loading) head.Text = Count(_box.Text); };

        var barRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        barRight.Children.Add(Btn("关闭 (Esc)", "GhostBtn", Close));
        _translateBtn = Btn("翻译 (Ctrl+Enter)", "OutlineBtn", FireTranslate);
        _copyBtn = Btn("复制 (Ctrl+C)", "PrimaryBtn", FireCopy);
        barRight.Children.Add(_translateBtn);
        barRight.Children.Add(_copyBtn);

        var settingsBtn = Btn("设置", "GhostBtn", () => OpenSettings?.Invoke());
        settingsBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { UiKit.Icon(UiKit.IconSettings, 12), new System.Windows.Controls.TextBlock { Text = " 设置", VerticalAlignment = VerticalAlignment.Center } },
        };
        settingsBtn.HorizontalAlignment = HorizontalAlignment.Left;

        var bar = new Grid { Margin = new Thickness(14, 10, 14, 12) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        UiKit.SetGrid(settingsBtn, col: 0);
        UiKit.SetGrid(barRight, col: 1);
        bar.Children.Add(settingsBtn);
        bar.Children.Add(barRight);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        UiKit.SetGrid(head);
        UiKit.SetGrid(_box, row: 1);
        UiKit.SetGrid(bar, row: 2);
        grid.Children.Add(head);
        grid.Children.Add(_box);
        grid.Children.Add(bar);
        Content = grid;

        PreviewKeyDown += OnKey;
        SizeChanged += (_, _) => RememberNormalSize();
        Closing += (_, _) => SaveSize();
        Closed += (_, _) => _closed = true;

        // 一打开就选中全部：多数时候识别得对，直接 Ctrl+C 走人；
        // 要改的话按一下方向键就取消选中了，不挡事。
        Loaded += (_, _) =>
        {
            if (_loading) return;
            _box.Focus();
            _box.SelectAll();
        };
    }

    internal void ShowRecognizing()
    {
        _loading = true;
        _box.IsReadOnly = true;
        _box.Text = "";
        _head.Text = "正在识别文字…（本机处理，不上传截图）";
        _copyBtn.IsEnabled = _translateBtn.IsEnabled = false;
    }

    internal bool SetRecognitionResult(string text)
    {
        if (_closed) return false;
        _loading = false;
        _box.IsReadOnly = false;
        _box.Text = text;
        _head.Text = Count(text);
        _copyBtn.IsEnabled = _translateBtn.IsEnabled = true;
        // 后台完成不能抢回用户已经切走的焦点。
        if (IsActive) _box.Focus();
        _box.SelectAll();
        return true;
    }

    internal void SetRecognitionError(string message)
    {
        if (_closed) return;
        _head.Text = message;
    }

    void RememberNormalSize()
    {
        if (WindowState != WindowState.Normal) return;
        if (!double.IsFinite(ActualWidth) || !double.IsFinite(ActualHeight)) return;
        if (ActualWidth < MinWidth || ActualHeight < MinHeight) return;

        _lastNormalWidth = ActualWidth;
        _lastNormalHeight = ActualHeight;
    }

    void SaveSize()
    {
        var settings = SettingsService.Instance.Current;
        settings.OcrResultWidth = _lastNormalWidth;
        settings.OcrResultHeight = _lastNormalHeight;
        SettingsService.Instance.Save();
    }

    void OnKey(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                break;
            // 框里没选中任何东西时 Ctrl+C 才当成「复制全部并关窗」。
            // 选了一段的话让文本框自己复制那一段——在能编辑的框里
            // 抢掉 Ctrl+C 会很别扭。
            case Key.C when ctrl && _box.SelectionLength == 0:
                e.Handled = true;
                FireCopy();
                break;
            case Key.Enter when ctrl:
                e.Handled = true;
                FireTranslate();
                break;
        }
    }

    static string Count(string s)
    {
        var n = s.Trim().Length;
        return n == 0 ? "空的" : $"{n} 个字符　·　可以改完再复制或翻译";
    }

    void FireCopy() => Fire(t => Copy?.Invoke(t));

    void FireTranslate() => Fire(t => Translate?.Invoke(t));

    /// <summary>
    /// 收工。跟 LongShotWindow 一样只认第一次：Close 到窗口真的没了之间还在处理消息，
    /// 这中间再按一次就会把动作干两遍，而且第二次 Close 会撞在正在关闭的窗口上抛异常。
    /// </summary>
    void Fire(Action<string> run)
    {
        if (_fired || _loading || _closed) return;
        var text = _box.Text.TrimEnd();
        if (string.IsNullOrWhiteSpace(text)) return;   // 保留代码缩进，但纯空白不触发动作

        _fired = true;
        Close();
        run(text);
    }

    bool _fired;

    Button Btn(string label, string style, Action onClick)
    {
        var b = new Button
        {
            Content = label,
            MinWidth = 84,
            Height = 30,
            Margin = new Thickness(8, 0, 0, 0),
        };
        b.SetResourceReference(StyleProperty, style);
        b.Click += (_, _) => onClick();
        return b;
    }
}
