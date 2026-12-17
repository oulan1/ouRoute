using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ouRoute.App.Services;

/// <summary>
/// Attached behavior providing buttery 60-144Hz interpolated mouse-wheel scrolling
/// for any ScrollViewer or ListBox/TextBox without replacing control templates.
/// </summary>
public static class SmoothScrollHelper
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothScrollHelper),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty ScrollStateProperty =
        DependencyProperty.RegisterAttached(
            "ScrollState",
            typeof(SmoothScrollState),
            typeof(SmoothScrollHelper));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private sealed class SmoothScrollState
    {
        public readonly ScrollViewer Viewer;
        public double TargetOffset;
        public double CurrentOffset;
        public bool Animating;
        public long LastTicks;

        public SmoothScrollState(ScrollViewer viewer)
        {
            Viewer = viewer;
            TargetOffset = viewer.VerticalOffset;
            CurrentOffset = viewer.VerticalOffset;
        }

        public void Start()
        {
            if (Animating) return;
            Animating = true;
            LastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRenderTick;
        }

        public void Stop()
        {
            if (!Animating) return;
            Animating = false;
            CompositionTarget.Rendering -= OnRenderTick;
        }

        private void OnRenderTick(object? sender, EventArgs e)
        {
            if (!Viewer.IsLoaded || !Animating || Viewer.ScrollableHeight <= 0)
            {
                Stop();
                return;
            }

            TargetOffset = Math.Clamp(TargetOffset, 0.0, Viewer.ScrollableHeight);

            long now = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((now - LastTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
            LastTicks = now;

            double diff = TargetOffset - CurrentOffset;
            double eps = Viewer.CanContentScroll ? 0.01 : 0.35;
            if (Math.Abs(diff) < eps)
            {
                Viewer.ScrollToVerticalOffset(TargetOffset);
                CurrentOffset = TargetOffset;
                Stop();
                return;
            }

            double factor = 1.0 - Math.Exp(-14.0 * dt);
            CurrentOffset += diff * factor;
            Viewer.ScrollToVerticalOffset(CurrentOffset);
        }
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer sv)
        {
            if ((bool)e.NewValue)
                Attach(sv);
            else
                Detach(sv);
        }
        else if (d is FrameworkElement fe)
        {
            if ((bool)e.NewValue)
            {
                fe.Loaded -= OnElementLoaded;
                fe.Loaded += OnElementLoaded;
            }
            else
            {
                fe.Loaded -= OnElementLoaded;
                if (FindVisualChild<ScrollViewer>(fe) is { } svChild)
                    Detach(svChild);
            }
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject obj)
        {
            var sv = FindVisualChild<ScrollViewer>(obj);
            if (sv is not null)
            {
                if (obj is ItemsControl)
                    sv.CanContentScroll = false;
                Attach(sv);
            }
        }
    }

    private static void Attach(ScrollViewer sv)
    {
        sv.PreviewMouseWheel -= OnPreviewMouseWheel;
        sv.PreviewMouseWheel += OnPreviewMouseWheel;
        sv.Unloaded -= OnViewerUnloaded;
        sv.Unloaded += OnViewerUnloaded;
        if (sv.GetValue(ScrollStateProperty) is null)
            sv.SetValue(ScrollStateProperty, new SmoothScrollState(sv));
    }

    private static void Detach(ScrollViewer sv)
    {
        sv.PreviewMouseWheel -= OnPreviewMouseWheel;
        sv.Unloaded -= OnViewerUnloaded;
        if (sv.GetValue(ScrollStateProperty) is SmoothScrollState state)
            state.Stop();
    }

    private static void OnViewerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv && sv.GetValue(ScrollStateProperty) is SmoothScrollState state)
            state.Stop();
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.ScrollableHeight <= 0 || e.Delta == 0)
            return;

        if (sv.GetValue(ScrollStateProperty) is not SmoothScrollState state)
        {
            state = new SmoothScrollState(sv);
            sv.SetValue(ScrollStateProperty, state);
        }

        if (!state.Animating)
        {
            state.CurrentOffset = sv.VerticalOffset;
            state.TargetOffset = sv.VerticalOffset;
        }

        // Handle both pixel-based ScrollViewers (~44px per wheel notch)
        // and logical item/line-based ScrollViewers (~2 units per wheel notch).
        double stepPerNotch = sv.CanContentScroll ? 2.0 : 44.0;
        double step = -(e.Delta / 120.0) * stepPerNotch;

        double prevTarget = state.TargetOffset;
        double nextTarget = Math.Clamp(prevTarget + step, 0.0, sv.ScrollableHeight);

        // If already at boundary in the requested direction, let parent ScrollViewer handle it.
        if (Math.Abs(nextTarget - prevTarget) < 0.001 && Math.Abs(sv.VerticalOffset - nextTarget) < 0.5)
            return;

        e.Handled = true;
        state.TargetOffset = nextTarget;
        state.Start();
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
                return typed;
            var nested = FindVisualChild<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }
}
