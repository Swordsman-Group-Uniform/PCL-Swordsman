using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using PCL.Core.Logging;
using PCL.Core.UI.Controls;
using PCL.Core.Utils.OS.Window;

namespace PCL;

/// <summary>
///     液态玻璃：整个启动器是一块圆角大玻璃，侧边栏与主界面共用同一层玻璃（用一条玻璃竖线分割），
///     侧边栏每一项与主界面每一张卡片都是一块小玻璃。
///     <para>
///         分工：<see cref="MaterialService" /> 负责系统后台模糊（玻璃后面得有东西可透），
///         本模块负责宿主侧自绘的玻璃层 —— 圆角、竖线、小玻璃的着色与高光边。
///         四层玻璃的不透明度都能在「设置 → 个性化 → 高级材质」里分别调。
///     </para>
///     <para>
///         实现要点：大玻璃的着色由 `PanForm` 背景 + 一块 `Grid.Row=1` 的着色浮层组成
///         （有壁纸时壁纸不透明，必须用浮层给壁纸蒙一层玻璃；没壁纸时只用 PanForm 背景，避免叠加两次变浑）。
///     </para>
/// </summary>
internal static class ModLiquidGlass
{
    /// <summary>整体玻璃的圆角半径：跟随设置里的「玻璃圆角」（默认 16）。</summary>
    private static double GlassCornerRadius => ModMaterial.CornerRadius;

    /// <summary>小玻璃（卡片）的圆角半径。</summary>
    private const double CardCornerRadius = 11d;


    /// <summary>玻璃竖线的宽度。</summary>
    private const double DividerWidth = 1.5d;

    private const string CardRimName = "RectGlassCardRim";

    /// <summary>着色浮层（有壁纸时给壁纸蒙玻璃用）。</summary>
    private static Border? _tintOverlay;

    /// <summary>光泽浮层（玻璃亮面 / 顶部微光）。</summary>
    private static Border? _sheenOverlay;

    /// <summary>
    ///     边缘折射环带。**必须放在内容之下**（只压住壁纸与着色层）——
    ///     放在内容之上会把整个界面再画一遍，表现为边缘严重重叠。
    /// </summary>
    private static RefractionBorder? _refractionRing;

    /// <summary>整块玻璃的 1px hairline + 顶部 specular（只有描边，不吃内容）。</summary>
    private static Border? _hairline;

    /// <summary>对角扫光（对齐 LiquidGlass Demo 的 screenAlpha / overlayWhite 高光带）。</summary>
    private static Border? _specularOverlay;

    /// <summary>顶部内发光（对齐 Demo 的 insetGlow：光从上方来，顶边最亮）。</summary>
    private static Border? _topGlowOverlay;

    // ── 以下数值直接对齐 LiquidGlass Demo（examples/frosted_liquid/app.rs 的像素着色器）──
    // Demo 的高光由三部分组成，这里按同样配方用 WPF 渐变画出来：
    //   ① insetGlow：exp 衰减的内发光，越靠顶越亮（borderWidth = 1.5px）
    //   ② screenAlpha：135° 对角渐变带，alpha 0.12 → 0.40 → 0（stops 0.33 / 0.66）
    //   ③ overlayWhite：同一条对角带上的白色高光，alpha 0.32 → 0.60 → 0
    // 我们这层玻璃底下是启动器界面（比 Demo 的桌面亮），所以整体压到 IntensityScale 避免糊字。
    private const double SpecularStopA = 0.33d;
    private const double SpecularStopB = 0.66d;
    private const double SpecularAlphaLow = 0.12d;
    private const double SpecularAlphaHigh = 0.40d;
    private const double OverlayAlphaLow = 0.32d;
    private const double OverlayAlphaHigh = 0.60d;
    private const double IntensityScale = 0.42d;

    private static bool _isApplied;

    // 原始值缓存（只可能有一份，用静态字段即可）
    private static bool _dividerOriginalsCaptured;
    private static Brush? _originalDividerFill;
    private static double _originalDividerWidth = double.NaN;
    private static Effect? _originalDividerEffect;
    private static Effect? _originalWallpaperEffect;
    private static Thickness _originalWallpaperMargin;
    private static bool _hasWallpaperOriginals;

    /// <summary>当前是否处于液态玻璃模式（且系统真的应用上了）。</summary>
    public static bool IsActive =>
        ModMaterial.IsAvailable &&
        ModMaterial.Kind == MaterialKind.LiquidGlass &&
        MaterialService.Applied == MaterialKind.LiquidGlass;

    /// <summary>
    ///     重新应用（或退出）液态玻璃。由 <see cref="ModMaterial" /> 在配置 / 主题 / 插件变化时调用。
    /// </summary>
    public static void Refresh()
    {
        try
        {
            if (!IsActive)
            {
                Clear();
                return;
            }

            Apply();
        }
        catch (Exception ex)
        {
            LogWrapper.Warn("Material", "应用液态玻璃失败：" + ex.Message);
        }
    }

    /// <summary>卡片创建时由 <see cref="MyCard" /> 调用。</summary>
    public static void OnCardLoaded(MyCard card)
    {
        if (!IsActive) return;
        StyleCard(card);
    }

    #region 应用

    private static void Apply()
    {
        var frm = ModMain.frmMain;
        if (frm?.PanForm is null) return;

        _isApplied = true;

        ApplyBigGlass(frm);
        ApplyDivider(frm);
        ApplyWallpaperFrost(frm);
        ApplyCards(frm);
        ApplyLoginPills(frm);
    }

    /// <summary>整块玻璃：圆角 + 着色浮层 + 光泽浮层 + 边框高光（顶部 specular）。</summary>
    private static void ApplyBigGlass(FormMain frm)
    {
        // ① 直角 → 圆角大玻璃
        try
        {
            frm.RectForm.RadiusX = GlassCornerRadius;
            frm.RectForm.RadiusY = GlassCornerRadius;
        }
        catch
        {
            // 忽略几何体已冻结等异常
        }

        var glassAlpha = Math.Clamp(ModMaterial.GlassOpacity, 0.05d, 1d);
        var themeColor = ThemeBackgroundColor();

        // ② 内容区着色浮层：壁纸不透明，必须在上方再蒙一层玻璃；没壁纸时 PanForm 背景本身就是玻璃
        var hasWallpaper = frm.ImgBack is not null && frm.ImgBack.Visibility == Visibility.Visible;
        if (hasWallpaper)
        {
            if (_tintOverlay is null)
            {
                _tintOverlay = new Border
                {
                    IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                Grid.SetRow(_tintOverlay, 1); // 只蒙内容区，标题栏那一行靠 PanForm 背景当玻璃
            }

            _tintOverlay.Background = new SolidColorBrush(WithAlpha(themeColor, glassAlpha));
            if (!frm.PanForm.Children.Contains(_tintOverlay))
                frm.PanForm.Children.Insert(Math.Min(2, frm.PanForm.Children.Count), _tintOverlay);
        }
        else if (_tintOverlay is not null && frm.PanForm.Children.Contains(_tintOverlay))
        {
            frm.PanForm.Children.Remove(_tintOverlay);
        }

        // ③ 光泽浮层（玻璃的「亮面」）：左上一抹白，模拟光照在玻璃上；盖在着色层之上、内容之下
        if (_sheenOverlay is null)
        {
            _sheenOverlay = new Border
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetRow(_sheenOverlay, 1);
        }

        _sheenOverlay.Background = MakeSheenBrush(glassAlpha);
        if (!frm.PanForm.Children.Contains(_sheenOverlay))
        {
            var tintIndex = _tintOverlay is not null && frm.PanForm.Children.Contains(_tintOverlay)
                ? frm.PanForm.Children.IndexOf(_tintOverlay) + 1
                : Math.Min(2, frm.PanForm.Children.Count);
            frm.PanForm.Children.Insert(tintIndex, _sheenOverlay);
        }

        // ③b 对角扫光 + 顶部内发光（对照 LiquidGlass Demo 重做的高光部分）
        //      Demo 的玻璃之所以「像玻璃」，靠的就是这两层：一条 135° 的渐变亮带扫过整块玻璃，
        //      加上光从上方打下来时顶边的那圈内发光。原来的实现只有左上角一抹白 + 1.2px 描边，
        //      所以看上去是「平的半透明色块」。
        if (_specularOverlay is null)
        {
            _specularOverlay = new Border
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetRow(_specularOverlay, 1);
        }

        _specularOverlay.Background = MakeSpecularBrush(glassAlpha);
        if (!frm.PanForm.Children.Contains(_specularOverlay))
            frm.PanForm.Children.Insert(OverlayIndex(frm, _sheenOverlay), _specularOverlay);

        if (_topGlowOverlay is null)
        {
            _topGlowOverlay = new Border
            {
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            Grid.SetRow(_topGlowOverlay, 1);
        }

        _topGlowOverlay.Background = MakeTopGlowBrush(glassAlpha);
        if (!frm.PanForm.Children.Contains(_topGlowOverlay))
            frm.PanForm.Children.Insert(OverlayIndex(frm, _specularOverlay), _topGlowOverlay);

        // ④ 边缘折射（真液态玻璃与普通毛玻璃的本质区别）：只取壁纸层做放大重采样，
        //    并且放在内容之下 —— 否则会把标题栏 / 卡片再画一遍，看起来就是「边缘严重重叠」
        var refraction = Math.Clamp(ModMaterial.GlassRefraction, 0d, 30d);
        if (refraction <= 0.01d)
        {
            // 不折射时连元素都不留，避免任何残留覆盖
            if (_refractionRing is not null && frm.PanForm.Children.Contains(_refractionRing))
                frm.PanForm.Children.Remove(_refractionRing);
        }
        else
        {
            if (_refractionRing is null)
            {
                _refractionRing = new RefractionBorder
                {
                    IsHitTestVisible = false,
                    Background = null,
                    BorderThickness = new Thickness(0d)
                };
                Grid.SetRow(_refractionRing, 1); // 只覆盖内容区：标题栏那一行没有壁纸可折射
            }

            _refractionRing.Source = frm.ImgBack;
            _refractionRing.CornerRadius = new CornerRadius(GlassCornerRadius);
            _refractionRing.RefractionStrength = refraction;
            _refractionRing.RingWidth = 8d + refraction * 0.6d;
            _refractionRing.BlurRadius = Math.Clamp(ModMaterial.Options.BlurRadius, 4d, 40d);
            _refractionRing.RingOpacity = 1d;
            if (!frm.PanForm.Children.Contains(_refractionRing))
                frm.PanForm.Children.Insert(Math.Min(1, frm.PanForm.Children.Count), _refractionRing);
        }

        // ⑤ 1px 白色 hairline + 顶部 specular（Apple 配方的 inset shadow）：只有描边，盖在最上层也不吃内容
        _hairline ??= new Border { IsHitTestVisible = false, Background = null };
        _hairline.CornerRadius = new CornerRadius(GlassCornerRadius);
        _hairline.BorderThickness = new Thickness(1.2d);
        _hairline.BorderBrush = MakeHairlineBrush(glassAlpha);
        Grid.SetRowSpan(_hairline, 99);
        Panel.SetZIndex(_hairline, 9);
        if (!frm.PanForm.Children.Contains(_hairline))
            frm.PanForm.Children.Add(_hairline);

    }

    /// <summary>侧边栏与主界面之间的玻璃竖线（复用窗口原本的那条 4px 阴影）。</summary>
    private static void ApplyDivider(FormMain frm)
    {
        var divider = frm.RectLeftShadow;
        if (divider is null) return;

        // 必须用独立标记：原值可能本来就是 null，用 ??= 会在第二次 Refresh 时把我们的白色发光当成原值
        if (!_dividerOriginalsCaptured)
        {
            _dividerOriginalsCaptured = true;
            _originalDividerFill = divider.Fill;
            _originalDividerWidth = divider.Width;
            _originalDividerEffect = divider.Effect;
        }


        var alpha = Math.Clamp(ModMaterial.DividerOpacity, 0d, 1d);
        divider.Width = DividerWidth;
        divider.Fill = MakeDividerBrush(alpha);
        divider.Effect = alpha <= 0.01d
            ? null
            : new DropShadowEffect
            {
                Color = Colors.White,
                ShadowDepth = 0d,
                Direction = 0d,
                BlurRadius = 7d,
                Opacity = alpha * 0.55d,
                RenderingBias = RenderingBias.Performance
            };
    }

    /// <summary>
    ///     壁纸磨砂：玻璃后面必须是被模糊过的画面，否则看着像「贴了一张半透明色纸」。
    ///     具体实现抽在 <see cref="ModWallpaperFrost" />（云母 / Aero 在 Windows 10 上也要用同一套）。
    /// </summary>
    private static void ApplyWallpaperFrost(FormMain frm)
    {
        _ = frm;
        ModWallpaperFrost.Apply(Math.Clamp(ModMaterial.Options.BlurRadius * 1.4d, 12d, 60d));
    }

    /// <summary>
    ///     登录方式的三个药丸（正版 / 离线 / 外置）也做成小玻璃。
    ///     <para>
    ///         <see cref="MyRadioButton" /> 本身就是 <see cref="Border" />（圆角 13.5 的药丸），
    ///         所以直接换底色为玻璃着色 + 1px 高光边；原值记在弱表里，退出玻璃模式时还原。
    ///         注意：这些控件的 <c>Tag</c> 被用作选项卡索引，**不能**拿来存原始样式。
    ///     </para>
    /// </summary>
    private static void ApplyLoginPills(FormMain frm)
    {
        var tabs = ModMain.frmLaunchLeft?.PanLoginTabs;
        if (tabs is null) return;

        var alpha = Math.Clamp(ModMaterial.PillOpacity, 0.05d, 1d);
        foreach (var child in tabs.Children)
            if (child is MyRadioButton pill)
                StylePill(pill, alpha);
    }

    /// <summary>药丸玻璃样式：着色 + 高光边。</summary>
    private static void StylePill(MyRadioButton pill, double alpha)
    {
        // 只在**第一次**看到这个药丸时记原值：AddOrUpdate 每次都会覆盖，
        // 结果把已经玻璃化的样式当成原值，退出玻璃模式后药丸恢复成玻璃配色
        if (!_pillOriginals.TryGetValue(pill, out _))
            _pillOriginals.Add(pill, new PillOriginal(pill.Background, pill.BorderBrush, pill.BorderThickness));

        pill.Background = new SolidColorBrush(WithAlpha(ThemeBackgroundColor(), alpha));
        pill.BorderThickness = new Thickness(1d);
        pill.BorderBrush = MakeRimBrush(0.55d * alpha);
    }

    /// <summary>还原药丸样式（退出玻璃模式）。</summary>
    private static void ClearPills(FormMain frm)
    {
        var tabs = ModMain.frmLaunchLeft?.PanLoginTabs;
        if (tabs is null) return;

        foreach (var child in tabs.Children)
        {
            if (child is not MyRadioButton pill) continue;
            if (!_pillOriginals.TryGetValue(pill, out var original)) continue;

            pill.Background = original.Background;
            pill.BorderBrush = original.BorderBrush;
            pill.BorderThickness = original.BorderThickness;
            _pillOriginals.Remove(pill);
        }
    }

    /// <summary>药丸的原始外观（弱引用保存，避免持有控件）。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MyRadioButton, PillOriginal>
        _pillOriginals = new();

    private sealed record PillOriginal(Brush? Background, Brush? BorderBrush, Thickness BorderThickness);

    /// <summary>主界面每一张卡片都变成一块小玻璃（圆角更大 + 一圈高光边）。</summary>
    private static void ApplyCards(FormMain frm)
    {
        foreach (var card in FindVisualChildren<MyCard>(frm))
            StyleCard(card);
    }

    private static void StyleCard(MyCard card)
    {
        card.CornerRadius = new CornerRadius(CardCornerRadius);
        card.BackgroundBlurRadius = Math.Clamp(ModMaterial.Options.BlurRadius * 1.2d, 12d, 40d);

        // 卡片自身的 BlurBorder 在开了模糊时只画背景、不画边框，所以高光边单独放一个浮层
        var rim = FindOverlay(card, CardRimName);
        if (rim is null)
        {
            rim = new Border
            {
                Name = CardRimName,
                IsHitTestVisible = false,
                Background = null,
                BorderThickness = new Thickness(1d),
                CornerRadius = new CornerRadius(CardCornerRadius)
            };
            card.Children.Add(rim);
        }

        rim.BorderBrush = MakeRimBrush(0.42d * Math.Clamp(ModMaterial.GlassOpacity, 0.05d, 1d));

        // 卡片阴影：Demo 里玻璃下面那圈 gaussian 阴影（SHADOW_OFFSET_Y / SOFTNESS / OPACITY）。
        // MyCard 自己本来就有一层 MyDropShadow（默认 3px、7% 不透明度，几乎看不见），
        // 这里把半径放大、往下方偏一点，让卡片「浮」起来。不透明度仍交给 MyCard 的悬停动画管，
        // 免得两边抢同一个属性。
        try
        {
            card.MainChrome.ShadowRadius = CardShadowRadius;
            card.MainChrome.Margin = CardShadowMargin;
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>卡片阴影的模糊半径（对齐 Demo 的 SHADOW_SOFTNESS）。</summary>
    private const double CardShadowRadius = 11d;

    /// <summary>卡片阴影的偏移：往下偏 1px（对齐 Demo 的 SHADOW_OFFSET_Y）。</summary>
    private static readonly Thickness CardShadowMargin = new(-3d, -3d, -3d, -4d);

    /// <summary>找出之前插进去的玻璃浮层（按名字，避免重复插入）。</summary>
    private static Border? FindOverlay(Panel panel, string name) =>
        panel.Children.OfType<Border>().FirstOrDefault(child => child.Name == name);

    private static void ClearCard(MyCard card)
    {
        card.CornerRadius = new CornerRadius(5d); // MyCard 的默认圆角
        card.BackgroundBlurRadius = 16d;          // BlurBorder 的默认磨砂半径
        var rim = FindOverlay(card, CardRimName);
        if (rim is not null) card.Children.Remove(rim);

        // 阴影还原成 MyCard 的出厂值（半径 3、四周 -3 且底部多 1px）
        try
        {
            card.MainChrome.ShadowRadius = 3d;
            card.MainChrome.Margin = new Thickness(-3d, -3d, -3d, -3d - ModBase.GetWPFSize(1d));
        }
        catch
        {
            // 忽略
        }
    }

    #endregion

    #region 还原

    /// <summary>放掉所有浮层引用（窗口已销毁时用）。</summary>
    private static void ReleaseOverlayReferences()
    {
        _tintOverlay = null;
        _sheenOverlay = null;
        _refractionRing = null;
        _hairline = null;
        _specularOverlay = null;
        _topGlowOverlay = null;
        _isApplied = false;
    }

    private static void Clear()
    {
        if (!_isApplied) return;
        _isApplied = false;

        try
        {
            var frm = ModMain.frmMain;
            if (frm is null)
            {
                // 窗口已经没了：直接丢引用，避免新窗口 Insert 时抛「element already has a logical parent」
                ReleaseOverlayReferences();
                return;
            }

            // 圆角恢复
            try
            {
                var radius = ModMaterial.CornerRadius;
                frm.RectForm.RadiusX = radius;
                frm.RectForm.RadiusY = radius;
            }
            catch
            {
                // 忽略
            }

            // 着色 / 光泽 / 折射 / hairline 移除
            if (_tintOverlay is not null) frm.PanForm.Children.Remove(_tintOverlay);
            if (_sheenOverlay is not null) frm.PanForm.Children.Remove(_sheenOverlay);
            if (_refractionRing is not null) frm.PanForm.Children.Remove(_refractionRing);
            if (_hairline is not null) frm.PanForm.Children.Remove(_hairline);
            if (_specularOverlay is not null) frm.PanForm.Children.Remove(_specularOverlay);
            if (_topGlowOverlay is not null) frm.PanForm.Children.Remove(_topGlowOverlay);


            // 竖线恢复
            var divider = frm.RectLeftShadow;
            if (divider is not null)
            {
                divider.Fill = _originalDividerFill;
                if (!double.IsNaN(_originalDividerWidth)) divider.Width = _originalDividerWidth;
                divider.Effect = _originalDividerEffect;
            }

            // 壁纸磨砂恢复（共享工具，只还原一次；云母 / Aero 在 Win10 上也可能正在用它）
            ModWallpaperFrost.Clear();

            // 小玻璃恢复
            foreach (var card in FindVisualChildren<MyCard>(frm))
                ClearCard(card);
            ClearPills(frm);
        }
        catch (Exception ex)
        {
            LogWrapper.Warn("Material", "退出液态玻璃时还原失败：" + ex.Message);
        }
    }

    #endregion

    #region 工具

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in FindVisualChildren<T>(child)) yield return descendant;
        }
    }

    /// <summary>
    ///     玻璃边框：顶边 specular 高光 + 底部暗边。
    ///     <para>
    ///         参考 `liquid-glass-main` 示例（D3D11 像素着色器版）的两个关键光效：
    ///         `TOP_LIGHT_STRENGTH`（顶部亮边）与 `LOWER_SHADOW_STRENGTH`（底部压暗），
    ///         这里用一条竖向渐变的描边烘出来，顶白、底黑。
    ///     </para>
    /// </summary>
    private static Brush MakeHairlineBrush(double glassAlpha)
    {
        var white = Math.Clamp(0.55d * glassAlpha, 0d, 1d);
        var dark = Math.Clamp(0.5d * glassAlpha, 0d, 1d);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(0d, 1d)
        };
        brush.GradientStops.Add(Stop(white, 0d, false));          // 顶边 specular
        brush.GradientStops.Add(Stop(white * 0.45d, 0.06d, false));
        brush.GradientStops.Add(Stop(white * 0.22d, 0.22d, false));
        brush.GradientStops.Add(Stop(white * 0.16d, 0.72d, false));
        brush.GradientStops.Add(Stop(dark * 0.55d, 0.9d, true));   // 底部暗边起
        brush.GradientStops.Add(Stop(dark, 1d, true));             // 底边压暗到底
        brush.Freeze();
        return brush;

        static GradientStop Stop(double a, double offset, bool isDark) =>
            new(isDark
                    ? Color.FromArgb((byte)Math.Round(Math.Clamp(a, 0d, 1d) * 255d), 0, 0, 0)
                    : Color.FromArgb((byte)Math.Round(Math.Clamp(a, 0d, 1d) * 255d), 255, 255, 255),
                offset);
    }

    /// <summary>小玻璃（卡片 / 侧边栏项）的高光边：配方同上，但更淡。</summary>
    private static Brush MakeRimBrush(double alpha)
    {
        alpha = Math.Clamp(alpha, 0d, 1d);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(0d, 1d)
        };
        brush.GradientStops.Add(
            new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 255d), 255, 255, 255), 0d));
        brush.GradientStops.Add(
            new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 0.3d * 255d), 255, 255, 255), 0.12d));
        brush.GradientStops.Add(
            new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 0.22d * 255d), 255, 255, 255), 0.75d));
        brush.GradientStops.Add(
            new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 0.45d * 255d), 255, 255, 255), 1d));
        brush.Freeze();
        return brush;
    }

    /// <summary>玻璃亮面：左上角一抹白，向右下淡出（相当于 Web 里的 brightness + 高光渐变）。</summary>
    private static Brush MakeSheenBrush(double glassAlpha)
    {
        var alpha = Math.Clamp(0.16d * glassAlpha, 0d, 1d);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(0.75d, 1d)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 255d), 255, 255, 255), 0d));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 0.35d * 255d), 255, 255, 255), 0.35d));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1d));
        brush.Freeze();
        return brush;
    }

    /// <summary>
    ///     对角扫光：对照 LiquidGlass Demo 的 screenAlpha + overlayWhite。
    ///     <para>
    ///         Demo 用 <c>gradientAlpha(position, 0.33, 0.66, 0.12, 0.40)</c> 画一条 135° 的渐变带：
    ///         0 → 0.33 由 0 升到 0.12、0.33 → 0.66 升到 0.40、0.66 → 1 落回 0，
    ///         再叠一层更强的白色 overlay（0.32 → 0.60）。这里用同一条 135° 线性渐变复现，
    ///         并把整体强度乘 <see cref="IntensityScale" /> —— 玻璃底下是启动器界面，取满值会把字糊掉。
    ///     </para>
    /// </summary>
    private static Brush MakeSpecularBrush(double glassAlpha)
    {
        var scale = Math.Clamp(glassAlpha, 0.05d, 1d) * IntensityScale;
        var brush = new LinearGradientBrush
        {
            // 135°：左上 → 右下
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(1d, 1d)
        };
        // 色标按 offset 升序排列（WPF 的渐变按 offset 走，写乱序迟早出问题）
        //   0 → low：起亮  low → high：Demo 的 0.33/0.66 两个拐点（中间再叠一层 overlayWhite 的峰值）
        //   high → 0：收尾
        brush.GradientStops.Add(White(0d, 0d));
        brush.GradientStops.Add(White(SpecularAlphaLow * scale * 0.55d, SpecularStopA * 0.65d));
        brush.GradientStops.Add(White(SpecularAlphaLow * scale, SpecularStopA));
        brush.GradientStops.Add(White(OverlayAlphaLow * scale, (SpecularStopA + SpecularStopB) * 0.5d));
        brush.GradientStops.Add(White(SpecularAlphaHigh * scale, SpecularStopB));
        brush.GradientStops.Add(White(OverlayAlphaHigh * scale * 0.6d, SpecularStopB + 0.10d));
        brush.GradientStops.Add(White(SpecularAlphaLow * scale * 0.4d, 0.86d));
        brush.GradientStops.Add(White(0d, 1d));
        brush.Freeze();
        return brush;

        static GradientStop White(double alpha, double offset) =>
            new(Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0d, 1d) * 255d), 255, 255, 255), offset);
    }

    /// <summary>
    ///     顶部内发光：对照 Demo 的 insetGlow（<c>exp(-0.5·(d/borderWidth)²) · insetDirection</c>，
    ///     光从上方来、所以顶边最亮）。用一条竖向渐变近似那个指数衰减。
    /// </summary>
    private static Brush MakeTopGlowBrush(double glassAlpha)
    {
        var alpha = Math.Clamp(glassAlpha, 0.05d, 1d) * IntensityScale * 0.55d;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(0d, 1d)
        };
        brush.GradientStops.Add(White(alpha, 0d));
        brush.GradientStops.Add(White(alpha * 0.55d, 0.02d));
        brush.GradientStops.Add(White(alpha * 0.22d, 0.06d));
        brush.GradientStops.Add(White(alpha * 0.06d, 0.14d));
        brush.GradientStops.Add(White(0d, 0.26d));
        brush.GradientStops.Add(White(0d, 1d));
        brush.Freeze();
        return brush;

        static GradientStop White(double value, double offset) =>
            new(Color.FromArgb((byte)Math.Round(Math.Clamp(value, 0d, 1d) * 255d), 255, 255, 255), offset);
    }

    /// <summary>求某个浮层在 PanForm 里的插入位置（紧跟在它后面，保证叠放顺序稳定）。</summary>
    private static int OverlayIndex(FormMain frm, Border? after)
    {
        if (after is not null && frm.PanForm.Children.Contains(after))
            return frm.PanForm.Children.IndexOf(after) + 1;
        return Math.Min(2, frm.PanForm.Children.Count);
    }

    /// <summary>玻璃竖线：两端淡、中断亮，像玻璃的折射高光。</summary>
    private static Brush MakeDividerBrush(double alpha)
    {
        alpha = Math.Clamp(alpha, 0d, 1d);
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0d, 0d),
            EndPoint = new Point(0d, 1d)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 0.15d * 255d), 255, 255, 255), 0d));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 255d), 255, 255, 255), 0.5d));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(alpha * 0.15d * 255d), 255, 255, 255), 1d));
        brush.Freeze();
        return brush;
    }

    private static Color ThemeBackgroundColor()
    {
        try
        {
            if (System.Windows.Application.Current?.TryFindResource("ColorBrushBackground") is SolidColorBrush brush)
                return brush.Color;
        }
        catch
        {
            // 忽略
        }

        return Color.FromRgb(0x20, 0x20, 0x20);
    }

    private static Color WithAlpha(Color color, double alpha)
    {
        var a = (byte)Math.Round(Math.Clamp(alpha, 0d, 1d) * 255d);
        return Color.FromArgb(a, color.R, color.G, color.B);
    }

    #endregion
}
