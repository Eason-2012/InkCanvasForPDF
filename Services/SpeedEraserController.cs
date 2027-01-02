using System;
using System.Collections.Generic;

namespace InkCanvasForPDF.Services;

/// <summary>智能擦速度橡皮控制器（纯逻辑，不依赖 WPF 控件）：按屏幕 DIP 移动速度输出橡皮直径（DIP）。
/// 规则：慢速→最小（0.5×基础）、中速→标准（基础）、快速清扫→最大（最多 10/3×且封顶 160 DIP）；
/// 增粗需持续高速证据，缩小需保持/确认，滑块灵敏度只增益超过分界速度的清扫段。</summary>
public sealed class SpeedEraserController
{
    public const double MaxDiameterCapDip = 160.0;
    public const double HistoryWindowSeconds = 0.080;
    public const double FineWindowSeconds = 0.140;
    public const double FineHoldSpeed = 20.0;
    public const double FineReleaseSpeed = 35.0;
    public const double FineToStandardSpeed = 100.0;
    public const double SweepEnterSpeed = 800.0;
    public const double SweepExitSpeed = 600.0;
    public const double LargeTargetSpeed = 1900.0;
    public const double FineEnterSeconds = 0.100;
    public const double FineReleaseSeconds = 0.160;
    public const double FineGrowthTauSeconds = 0.260;
    public const double FineShrinkTauSeconds = 0.200;
    public const double FineLogGrowthPerSecond = 3.0;
    public const double FineLogShrinkPerSecond = 4.0;
    public const double FineSettleSeconds = 0.040;
    public const double EvidenceStartSeconds = 0.100;
    public const double EvidenceFullSeconds = 0.240;
    public const double EvidenceDecaySeconds = 0.350;
    public const double HoldSeconds = 0.100;
    public const double SweepHoldSeconds = 0.650;
    public const double DecreaseConfirmationSeconds = 0.100;
    public const double SweepDecreaseConfirmationSeconds = 0.680;
    public const double DecreaseRatio = 0.08;
    public const double GrowthTauSeconds = 0.280;
    public const double LargeGrowthTauSeconds = 0.160;
    public const double ShrinkTauSeconds = 0.160;
    public const double SweepShrinkTauSeconds = 0.300;
    public const double MaxLogGrowthPerSecond = 4.0;
    public const double LargeLogGrowthPerSecond = 6.0;
    public const double MaxLogShrinkPerSecond = 4.0;
    public const double SweepLogShrinkPerSecond = 2.2;
    public const double SweepEntryFraction = 0.50;
    public const double SweepExitFraction = 0.25;
    public const double IdleStartSeconds = 0.280;
    public const double IdleTauSeconds = 0.200;
    public const double IdleLogShrinkPerSecond = 4.0;
    public const double MovementNoiseDistance = 0.75;
    public const double SettleLogTolerance = 0.003;
    private const double SegmentRetentionSeconds = 0.200;
    private const double SubStepSeconds = 0.004;

    private readonly struct MotionSegment
    {
        public readonly double StartTime, EndTime, Distance, X0, Y0, X1, Y1;
        public MotionSegment(double startTime, double endTime, double distance, double x0, double y0, double x1, double y1)
        {
            StartTime = startTime; EndTime = endTime; Distance = distance;
            X0 = x0; Y0 = y0; X1 = x1; Y1 = y1;
        }
    }

    private readonly List<MotionSegment> _segments = new(32);

    private bool _initialized;
    private double _time;
    private double _baseDip, _minDip, _standardDip, _maxDip;
    private double _logMin, _logStandard, _logMax, _logRange;
    private double _sweepGain = 1.0;

    private double _logDiameter, _logTarget;
    private double _speed, _sweepSpeed, _fineSpeed;
    private double _lastMovementTime;
    private double _anchorX, _anchorY;
    private double _lastX, _lastY;

    private double _sweepEvidence;
    private bool _sweepQualified, _sweeping;

    private bool _fineHeld;
    private int _fineDirection, _finePendingDirection;
    private double _fineEnterEvidence, _fineReleaseEvidence, _fineChangeEvidence, _fineStableSeconds;

    private double _holdUntil;
    private bool _decreasePending, _shrinking;
    private double _decreaseSince, _decreaseConfirmation = DecreaseConfirmationSeconds;

    /// <summary>当前实际直径（DIP）。</summary>
    public double DiameterDip => _initialized ? Math.Exp(_logDiameter) : 32.0;
    /// <summary>当前目标直径（DIP）。</summary>
    public double TargetDip => _initialized ? Math.Exp(_logTarget) : 32.0;
    /// <summary>当前 80ms 窗口移动速度（DIP/s）。</summary>
    public double Speed => _speed;

    /// <summary>重置会话：x/y 为屏幕 DIP 坐标，seconds 为单调递增秒；初始直径取基础标准直径 D。</summary>
    public void Reset(double x, double y, double seconds, double baseDiameterDip, int sensitivity)
    {
        double baseDip = IsFinitePositive(baseDiameterDip) ? baseDiameterDip : 32.0;
        _baseDip = baseDip;
        _standardDip = baseDip;
        _minDip = baseDip * 0.5;
        _maxDip = Math.Max(_standardDip, Math.Min(_standardDip * (10.0 / 3.0), MaxDiameterCapDip));
        _logMin = Math.Log(_minDip);
        _logStandard = Math.Log(_standardDip);
        _logMax = Math.Log(_maxDip);
        _logRange = _logMax - _logStandard;
        _sweepGain = sensitivity == 0 ? 0.85 : sensitivity == 2 ? 1.15 : 1.0;

        _time = double.IsFinite(seconds) ? seconds : 0.0;
        _segments.Clear();
        _speed = _sweepSpeed = _fineSpeed = 0.0;
        _lastMovementTime = _time;
        double sx = double.IsFinite(x) ? x : 0.0;
        double sy = double.IsFinite(y) ? y : 0.0;
        _anchorX = _lastX = sx;
        _anchorY = _lastY = sy;
        _logDiameter = _logTarget = _logStandard;
        _sweepEvidence = 0.0;
        _sweepQualified = false;
        _sweeping = false;
        _fineHeld = false;
        _fineDirection = _finePendingDirection = 0;
        _fineEnterEvidence = _fineReleaseEvidence = _fineChangeEvidence = _fineStableSeconds = 0.0;
        _holdUntil = _time;
        _decreasePending = _shrinking = false;
        _decreaseSince = _time;
        _decreaseConfirmation = DecreaseConfirmationSeconds;
        _initialized = true;
    }

    /// <summary>新输入点（屏幕 DIP 坐标）：追加运动段并推进到 seconds，返回当前直径（DIP）。</summary>
    public double Update(double x, double y, double seconds)
    {
        if (!_initialized || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(seconds) || seconds <= _time)
            return DiameterDip;

        double duration = seconds - _time;
        double dx = x - _lastX, dy = y - _lastY;
        double distance = Math.Sqrt(dx * dx + dy * dy);
        bool effective = Math.Sqrt((x - _anchorX) * (x - _anchorX) + (y - _anchorY) * (y - _anchorY)) >= MovementNoiseDistance;

        if (duration <= 1.0)
        {
            if (duration > 1e-9)
                AddSegment(new MotionSegment(_time, seconds, distance, _lastX, _lastY, x, y));
            if (effective)
                _lastMovementTime = seconds;
        }
        AdvanceState(seconds);

        if (effective)
        {
            _anchorX = x;
            _anchorY = y;
            _lastMovementTime = Math.Max(_lastMovementTime, seconds);
        }
        _lastX = x;
        _lastY = y;
        return DiameterDip;
    }

    /// <summary>无新输入时由定时器驱动推进（静止时速度衰减、精细/空闲缩小），返回当前直径（DIP）。</summary>
    public double Advance(double seconds)
    {
        if (!_initialized || !double.IsFinite(seconds) || seconds <= _time)
            return DiameterDip;
        AdvanceState(seconds);
        return DiameterDip;
    }

    private void AdvanceState(double endSeconds)
    {
        while (_time < endSeconds)
        {
            double end = Math.Min(endSeconds, _time + SubStepSeconds);
            if (end <= _time)
            {
                _time = endSeconds;
                break;
            }
            double mid = (_time + end) * 0.5;
            _speed = MotionSpeed(mid, HistoryWindowSeconds);
            _fineSpeed = MotionSpeed(mid, FineWindowSeconds);
            FollowTarget(end, TargetLogDiameter(_speed), _speed);
            _time = end;
        }
        if (_time < endSeconds)
            _time = endSeconds;
    }

    private void AddSegment(MotionSegment segment)
    {
        _segments.Add(segment);
        double cutoff = _time - SegmentRetentionSeconds;
        int expired = 0;
        while (expired < _segments.Count && _segments[expired].EndTime <= cutoff)
            ++expired;
        if (expired > 0)
            _segments.RemoveRange(0, expired);
        if (_segments.Count > 0 && _segments[0].StartTime < cutoff)
        {
            var first = _segments[0];
            double span = first.EndTime - first.StartTime;
            if (span > 1e-9)
            {
                double f = Math.Clamp((cutoff - first.StartTime) / span, 0.0, 1.0);
                _segments[0] = new MotionSegment(cutoff, first.EndTime, first.Distance * (1.0 - f),
                    first.X0 + (first.X1 - first.X0) * f, first.Y0 + (first.Y1 - first.Y0) * f, first.X1, first.Y1);
            }
        }
        if (_segments.Count > 128)
            _segments.RemoveAt(0);
    }

    private double MotionSpeed(double seconds, double windowSeconds)
    {
        if (windowSeconds <= 0)
            return 0.0;
        double distance = 0.0;
        foreach (var s in _segments)
        {
            double start = Math.Max(s.StartTime, seconds - windowSeconds);
            double end = Math.Min(s.EndTime, seconds);
            if (end > start && s.EndTime > s.StartTime)
                distance += s.Distance * (end - start) / (s.EndTime - s.StartTime);
        }
        return distance / windowSeconds;
    }

    private double SweepActionSpeed(double speed)
    {
        if (Math.Abs(_sweepGain - 1.0) < 1e-9 || speed <= FineToStandardSpeed)
            return speed;
        return FineToStandardSpeed + (speed - FineToStandardSpeed) * _sweepGain;
    }

    private double ReferenceTargetDip(double speed)
    {
        speed = double.IsFinite(speed) ? Math.Max(0.0, speed) : 0.0;
        if (speed <= FineHoldSpeed)
            return _minDip;
        if (speed < FineToStandardSpeed)
            return _minDip + (_standardDip - _minDip) * SmoothStep((speed - FineHoldSpeed) / (FineToStandardSpeed - FineHoldSpeed));
        speed = SweepActionSpeed(speed);
        double amount = SmoothStep((speed - SweepEnterSpeed) / (LargeTargetSpeed - SweepEnterSpeed));
        return _standardDip * Math.Exp(amount * Math.Log(_maxDip / _standardDip));
    }

    private double TargetLogDiameter(double speed) => Math.Log(ReferenceTargetDip(speed));

    private void ObserveFineIntent(double referenceTarget, double dt, bool sweepPermitted)
    {
        if (sweepPermitted)
        {
            _fineHeld = false;
            _fineEnterEvidence = _fineReleaseEvidence = 0.0;
            _fineDirection = 1;
            _finePendingDirection = 0;
            _fineChangeEvidence = 0.0;
            return;
        }
        bool idle = _time >= _lastMovementTime + IdleStartSeconds;
        double speed = idle ? 0.0 : _fineSpeed;
        if (idle)
            _fineEnterEvidence = Math.Max(_fineEnterEvidence, Math.Min(FineEnterSeconds, _time - _lastMovementTime));
        if (speed <= FineHoldSpeed * (1.0 + 1e-5))
            _fineEnterEvidence = Math.Min(FineEnterSeconds, _fineEnterEvidence + dt);
        else
            _fineEnterEvidence = Math.Max(0.0, _fineEnterEvidence - dt * (speed < FineReleaseSpeed ? 0.25 : 2.0));

        if (_fineHeld && speed >= FineReleaseSpeed)
            _fineReleaseEvidence = Math.Min(FineReleaseSeconds, _fineReleaseEvidence + dt);
        else
            _fineReleaseEvidence = Math.Max(0.0, _fineReleaseEvidence - 2.0 * dt);

        if (!_fineHeld && _fineEnterEvidence >= FineEnterSeconds)
        {
            _fineHeld = true;
            _fineDirection = -1;
            _fineReleaseEvidence = _fineChangeEvidence = 0.0;
            _finePendingDirection = 0;
        }
        if (_fineHeld && _fineReleaseEvidence >= FineReleaseSeconds)
        {
            _fineHeld = false;
            _fineDirection = 1;
            _fineEnterEvidence = _fineChangeEvidence = 0.0;
            _finePendingDirection = 0;
        }

        double goal = _fineHeld ? _logMin : referenceTarget;
        double current = Math.Min(_logDiameter, _logStandard);
        int direction = goal > current + 1e-9 ? 1 : goal < current - 1e-9 ? -1 : 0;
        if (direction == 0 || direction == _fineDirection)
        {
            _fineChangeEvidence = Math.Max(0.0, _fineChangeEvidence - 2.0 * dt);
            if (_fineChangeEvidence == 0.0)
                _finePendingDirection = 0;
            return;
        }
        if (_finePendingDirection != 0 && _finePendingDirection != direction)
        {
            _fineChangeEvidence = Math.Max(0.0, _fineChangeEvidence - 2.0 * dt);
            if (_fineChangeEvidence > 0.0)
                return;
        }
        _finePendingDirection = direction;
        double confirmation = direction > 0 ? FineReleaseSeconds : FineEnterSeconds;
        _fineChangeEvidence = Math.Min(confirmation, _fineChangeEvidence + dt);
        if (_fineChangeEvidence >= confirmation)
        {
            _fineDirection = direction;
            _finePendingDirection = 0;
            _fineChangeEvidence = 0.0;
        }
    }

    private void FollowFineTarget(double target, double dt)
    {
        int direction = target > _logDiameter + 1e-9 ? 1 : target < _logDiameter - 1e-9 ? -1 : 0;
        if (direction != 0 && direction != _fineDirection)
            return;
        _logDiameter = Follow(_logDiameter, target, dt,
            direction > 0 ? FineGrowthTauSeconds : FineShrinkTauSeconds,
            direction > 0 ? FineLogGrowthPerSecond : FineLogShrinkPerSecond);
        if (_fineStableSeconds >= FineSettleSeconds && Math.Abs(_logDiameter - target) <= SettleLogTolerance)
            _logDiameter = target;
    }

    private void FollowTarget(double endTime, double target, double realMotionSpeed)
    {
        double startTime = _time;
        double dt = endTime - startTime;
        if (dt <= 0.0)
            return;
        double previousTarget = _logTarget;
        _time = endTime;

        double sweepSpeed = SweepActionSpeed(realMotionSpeed);
        _sweepSpeed = sweepSpeed;
        if (sweepSpeed >= SweepEnterSpeed)
            _sweepQualified = true;
        else if (realMotionSpeed > 0.0 && sweepSpeed < SweepExitSpeed)
            _sweepQualified = false;

        bool qualifies = _sweepQualified && sweepSpeed >= SweepEnterSpeed;
        double strength = qualifies
            ? 0.4 + 0.6 * SmoothStep((sweepSpeed - SweepEnterSpeed) / (LargeTargetSpeed - SweepEnterSpeed))
            : 0.0;
        double leak = Math.Exp(-dt / EvidenceDecaySeconds);
        _sweepEvidence = Math.Min(EvidenceFullSeconds,
            _sweepEvidence * leak + strength * EvidenceDecaySeconds * (1.0 - leak));
        bool sweepPermitted = qualifies && _sweepEvidence >= EvidenceStartSeconds;

        double fineReference = TargetLogDiameter(Math.Min(_fineSpeed, FineToStandardSpeed));
        ObserveFineIntent(fineReference, dt, sweepPermitted);
        double fineTarget = _fineHeld ? _logMin : fineReference;

        if (_logDiameter <= _logStandard + 1e-9 && (target <= _logStandard || (_fineHeld && !sweepPermitted)))
            target = fineTarget;

        _logTarget = target;
        _fineStableSeconds = Math.Abs(fineTarget - previousTarget) <= 1e-9 ? _fineStableSeconds + dt : 0.0;

        bool CanSettle(double goal)
        {
            if (goal <= _logStandard && _logDiameter <= _logStandard + SettleLogTolerance)
                return _fineStableSeconds >= FineSettleSeconds;
            return true;
        }

        double idleStart = _lastMovementTime + IdleStartSeconds;

        void FollowShrink(double goal, double elapsed, double tau, double rate)
        {
            double before = _logDiameter;
            double after = Follow(before, goal, elapsed, tau, rate);
            if (before > _logStandard && goal < _logStandard && after < _logStandard)
            {
                double gap = before - goal;
                double boundary = _logStandard - goal;
                double limit = tau * rate;
                double crossing = boundary >= limit
                    ? (before - _logStandard) / rate
                    : Math.Max(0.0, (gap - limit) / rate) + tau * Math.Log(Math.Min(gap, limit) / boundary);
                _logDiameter = _logStandard;
                _logTarget = fineTarget;
                FollowFineTarget(fineTarget, Math.Max(0.0, elapsed - crossing));
            }
            else
            {
                _logDiameter = after;
            }
        }

        // 低区（当前与目标都不超过标准）：精细速度映射 + 方向确认
        if (_logDiameter <= _logStandard + 1e-9 && target <= _logStandard)
        {
            _sweeping = false;
            ResetDecrease();
            _holdUntil = endTime;
            if (!qualifies)
                _sweepQualified = false;
            FollowFineTarget(target, dt);
            return;
        }

        // 空闲：距上次有效移动 ≥0.28s → 缩回最小
        if (endTime >= idleStart)
        {
            double elapsed = endTime - Math.Max(startTime, idleStart);
            target = _logMin;
            _logTarget = target;
            _sweepQualified = false;
            ResetDecrease();
            _holdUntil = endTime;
            FollowShrink(target, elapsed, IdleTauSeconds, IdleLogShrinkPerSecond);
            if (Math.Abs(_logDiameter - target) <= SettleLogTolerance && CanSettle(target))
                _logDiameter = target;
            if (_logDiameter <= _logStandard + SettleLogTolerance)
                _sweeping = false;
            return;
        }

        double range = _maxDip - _standardDip;
        double size = range > 0.0
            ? Math.Clamp((Math.Exp(_logDiameter) - _standardDip) / range, 0.0, 1.0)
            : 0.0;
        if (!_sweeping && size >= SweepEntryFraction && _sweepEvidence >= EvidenceFullSeconds * 0.8)
            _sweeping = true;
        if (_sweeping && size <= SweepExitFraction)
            _sweeping = false;
        double resistance = _sweeping ? SmoothStep((size - 0.2) / 0.6) : 0.0;

        double difference = target - _logDiameter;
        bool smaller = difference <= Math.Log(1.0 - DecreaseRatio) || target <= _logStandard + 1e-9;

        if (!smaller && qualifies)
            _holdUntil = endTime + Blend(HoldSeconds, SweepHoldSeconds, resistance);

        if (difference >= 0.0)
        {
            ResetDecrease();
            double permitted = target;
            if (target > _logStandard)
            {
                double permission = SmoothStep((_sweepEvidence - EvidenceStartSeconds) / (EvidenceFullSeconds - EvidenceStartSeconds));
                double evidenceCap = _logStandard + permission * _logRange;
                permitted = Math.Min(target, evidenceCap);
                if (!qualifies)
                    return;
                if (permitted <= _logDiameter)
                    return;
            }
            double growth = SmoothStep(size);
            _logDiameter = Follow(_logDiameter, permitted, dt,
                Blend(GrowthTauSeconds, LargeGrowthTauSeconds, growth),
                Blend(MaxLogGrowthPerSecond, LargeLogGrowthPerSecond, growth));
            target = permitted;
        }
        else
        {
            if (!smaller && !_shrinking)
            {
                ResetDecrease();
                return;
            }
            if (!_decreasePending)
            {
                _decreasePending = true;
                _decreaseSince = startTime;
            }
            double confirmation = Blend(DecreaseConfirmationSeconds, SweepDecreaseConfirmationSeconds, resistance);
            _decreaseConfirmation = confirmation;
            double releaseStart = Math.Max(_holdUntil, _decreaseSince + confirmation);
            double elapsed = endTime - Math.Max(startTime, releaseStart);
            if (elapsed <= 0.0)
                return;
            _shrinking = true;
            FollowShrink(target, elapsed,
                Blend(ShrinkTauSeconds, SweepShrinkTauSeconds, resistance),
                Blend(MaxLogShrinkPerSecond, SweepLogShrinkPerSecond, resistance));
        }

        if (Math.Abs(_logDiameter - target) <= SettleLogTolerance && CanSettle(target))
        {
            _logDiameter = target;
            ResetDecrease();
        }
    }

    private void ResetDecrease()
    {
        _decreasePending = false;
        _shrinking = false;
        _decreaseConfirmation = 0.0;
    }

    private static double Follow(double current, double target, double seconds, double tau, double rate)
    {
        if (seconds <= 0.0 || tau <= 0.0 || rate <= 0.0)
            return current;
        double gap = Math.Abs(target - current);
        if (gap <= 1e-12)
            return target;
        double limit = tau * rate;
        double limitedTime = gap > limit ? (gap - limit) / rate : 0.0;
        double spent = Math.Min(seconds, limitedTime);
        double remainder = (gap - rate * spent) * Math.Exp(-(seconds - spent) / tau);
        return target + (current > target ? remainder : -remainder);
    }

    private static double SmoothStep(double value)
    {
        value = Math.Clamp(value, 0.0, 1.0);
        return value * value * (3.0 - 2.0 * value);
    }

    private static double Blend(double a, double b, double t) => a + (b - a) * t;

    private static bool IsFinitePositive(double value) => double.IsFinite(value) && value > 0.0;
}
