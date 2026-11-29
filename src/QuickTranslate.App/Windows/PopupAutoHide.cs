using System.Windows;
using System.Windows.Interop;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Platform.UnmanagedMethods;
using QuickTranslate.Platform.Win32;

namespace QuickTranslate.App.Windows;

/// <summary>
/// Connects popup visibility, interaction, and desktop clicks to dismissal.
/// </summary>
internal static class PopupAutoHide
{
    public static PopupAutoHideController Attach(Window window, TimeSpan delay)
    {
        // 生产计时器：Tick 负责到期隐藏（淡出优先），与状态机解耦
        DispatcherPopupAutoHideTimer? adapter = null;
        adapter = new DispatcherPopupAutoHideTimer(delay, (_, _) =>
        {
            // 隐藏时停表由控制器 OnHidden 处理，但 Tick 自身先 Stop 避免重入
            adapter!.Stop();
            if (window.IsVisible)
            {
                Dismiss(window);
            }
        });

        var controller = new PopupAutoHideController(adapter);

        window.IsVisibleChanged += (_, _) =>
        {
            // 每次显示重新计时；隐藏时停止并重置交互标记
            if (window.IsVisible)
            {
                controller.OnShown(window.IsMouseOver);
            }
            else
            {
                controller.OnHidden();
            }
        };

        // 悬停暂停：MouseEnter 停表，MouseLeave 若仍可见且未交互则重武装完整 delay
        // WHY：卡片是 WS_EX_NOACTIVATE 无焦点窗口，WPF 的 MouseEnter/Leave 仍可在未激活时触发
        window.MouseEnter += (_, _) => controller.OnMouseEnter();
        window.MouseLeave += (_, _) => controller.OnMouseLeave();

        // 用户与 Popup 交互（点击复制/关闭/朗读等）→ 视为主动使用，取消自动隐藏转为常驻
        window.PreviewMouseDown += (_, _) => controller.OnUserInteraction();
        return controller;
    }

    public static void DismissOnOutsideClick(Window window, IPointerPressSource? pointer, Func<bool> isEnabled)
    {
        if (pointer == null)
            return;

        void OnPressed(PhysicalPoint point)
        {
            if (!window.IsVisible || !isEnabled())
                return;

            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero && User32.GetWindowRect(handle, out var bounds) &&
                !new PhysicalRect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top).Contains(point))
            {
                Dismiss(window);
            }
        }

        window.IsVisibleChanged += (_, _) =>
        {
            if (window.IsVisible)
                pointer.PointerPressed += OnPressed;
            else
                pointer.PointerPressed -= OnPressed;
        };
        window.Closed += (_, _) => pointer.PointerPressed -= OnPressed;
    }

    private static void Dismiss(Window window)
    {
        if (window is IFadeOutHideable fadeOut)
            fadeOut.HideWithFade();
        else
            window.Hide();
    }
}
