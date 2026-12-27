using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace InkCanvasForPDF.Controls;

/// <summary>弹层入场动画（移植旧项目 PopupIntroAnimationBehavior）：
/// 150ms 淡入(0→1) + 缩放(0.925→1)，缓动 cubic-bezier(0.22,1,0.36,1)，缩放原点为顶部中央
/// （对应旧项目下方弹出时 origin=TopCenter）。仅用于主题色取色弹层，不影响 PopupFlyAnimator 的滑入。</summary>
public static class PopupIntroAnimator
{
    private static readonly Duration Duration = TimeSpan.FromMilliseconds(150);

    /// <summary>播放一次入场动画；重复播放会先清掉残留动画并重新预设初态。</summary>
    public static void Play(FrameworkElement root)
    {
        root.BeginAnimation(UIElement.OpacityProperty, null);

        var scale = new ScaleTransform(0.925, 0.925);
        root.RenderTransformOrigin = new Point(0.5, 0);   // 顶部中央
        root.RenderTransform = scale;
        root.Opacity = 0;

        var spline = new KeySpline(0.22, 1, 0.36, 1);
        spline.Freeze();

        var fade = new DoubleAnimationUsingKeyFrames { Duration = Duration };
        fade.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromPercent(1), spline));
        root.BeginAnimation(UIElement.OpacityProperty, fade);

        var scaleX = new DoubleAnimationUsingKeyFrames { Duration = Duration };
        scaleX.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromPercent(1), spline));
        var scaleY = new DoubleAnimationUsingKeyFrames { Duration = Duration };
        scaleY.KeyFrames.Add(new SplineDoubleKeyFrame(1, KeyTime.FromPercent(1), spline));

        // 播完清动画并落定终值，避免属性被动画时钟长期锁住
        scaleX.Completed += (_, _) =>
        {
            root.BeginAnimation(UIElement.OpacityProperty, null);
            root.Opacity = 1;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }
}
