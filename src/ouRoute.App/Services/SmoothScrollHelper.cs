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
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer sv)
        {
            if ((bool)e.NewValue)
                Attach(sv);
            else
                sv.PreviewMouseWheel -= OnPreviewMouseWheel;
        }
        else if (d is FrameworkElement fe)
        {
            if ((bool)e.NewValue)
                fe.Loaded += OnElementLoaded;
            else
                fe.Loaded -= OnElementLoaded;
        }
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is DependencyObject obj)
        {
            var sv = FindVisualChild<ScrollViewer>(obj);
            if (sv is not null)
                Attach(sv);
        }
    }

    private static void Attach(ScrollViewer sv)
    {
        sv.PreviewMouseWheel -= OnPreviewMouseWheel;
        sv.PreviewMouseWheel += OnPreviewMouseWheel;
        if (sv.GetValue(ScrollStateProperty) is null)
            sv.SetValue(ScrollStateProperty, new SmoothScrollState(sv));
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || sv.ScrollableHeight <= 0)
            return;

        if (sv.GetValue(ScrollStateProperty) is not SmoothScrollState state)
        {
            state = new SmoothScrollState(sv);
            sv.SetValue(ScrollStateProperty, state);
        }

        e.Handled = true;

        if (!state.Animating)
        {
            state.CurrentOffset = sv.VerticalOffset;
            state.TargetOffset = sv.VerticalOffset;
        }

        // Gentle step proportional to wheel delta (supports high-precision touchpads & mice)
        double step = -(e.Delta / 120.0) * 68.0;
        state.TargetOffset = Math.Clamp(state.TargetOffset + step, 0.0, sv.ScrollableHeight);

        if (!state.Animating)
        {
            state.Animating = true;
            state.LastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRenderTick;
        }

        void OnRenderTick(object? _, EventArgs __)
        {
            if (!sv.IsLoaded || !state.Animating || sv.ScrollableHeight <= 0)
            {
                state.Animating = false;
                CompositionTarget.Rendering -= OnRenderTick;
                return;
            }

            long now = Stopwatch.GetTimestamp();
            double dt = Math.Clamp((now - state.LastTicks) / (double)Stopwatch.Frequency, 0.001, 0.05);
            state.LastTicks = now;

            double diff = state.TargetOffset - state.CurrentOffset;
            if (Math.Abs(diff) < 0.45)
            {
                sv.ScrollToVerticalOffset(state.TargetOffset);
                state.CurrentOffset = state.TargetOffset;
                state.Animating = false;
                CompositionTarget.Rendering -= OnRenderTick;
                return;
            }

            double factor = 1.0 - Math.Exp(-16.0 * dt);
            state.CurrentOffset += diff * factor;
            sv.ScrollToVerticalOffset(state.CurrentOffset);
        }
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
