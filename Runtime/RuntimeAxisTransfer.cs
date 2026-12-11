using System.IO;

namespace VisualControlsBinder.Runtime;

internal sealed class RuntimeAxisTransfer
{
    private readonly RuntimeAxisCurve curve;
    private readonly RuntimeCurvePoint[] points;
    private readonly double[]? secondDerivatives;

    public RuntimeAxisTransfer(RuntimeAxisCurve curve)
    {
        this.curve = curve;
        if (!ValidValue(curve.Minimum) || !ValidValue(curve.LowerDeadzone) ||
            !ValidValue(curve.UpperDeadzone) || !ValidValue(curve.Maximum) ||
            curve.Minimum > curve.LowerDeadzone || curve.LowerDeadzone > 0 ||
            curve.UpperDeadzone < 0 || curve.UpperDeadzone > curve.Maximum)
        {
            throw new InvalidDataException("The response curve has invalid axis travel or dead zones.");
        }

        points = curve.Points?.ToArray() ?? [];
        if (!Enum.IsDefined(curve.Kind) || points.Length > 256 ||
            (points.Length < 2 && (curve.Kind != RuntimeCurveKind.Linear || points.Length != 0)) ||
            points.Any(point => !ValidValue(point.X) || !ValidValue(point.Y)))
        {
            throw new InvalidDataException("The response curve has invalid control points.");
        }
        if (curve.Kind == RuntimeCurveKind.CubicBezier)
        {
            if (points.Length < 4 || (points.Length - 1) % 3 != 0)
                throw new InvalidDataException("A Bézier curve needs two handles between successive anchors.");
            for (int i = 0; i < points.Length - 1; i += 3)
                if (points[i].X >= points[i + 3].X || points[i].X > points[i + 1].X ||
                    points[i + 1].X > points[i + 2].X || points[i + 2].X > points[i + 3].X)
                    throw new InvalidDataException("Bézier anchors and handles must follow the axis in order.");
        }
        else
        {
            for (int i = 1; i < points.Length; i++)
                if (points[i - 1].X >= points[i].X)
                    throw new InvalidDataException("Each response curve point needs a distinct, increasing input value.");
            if (curve.Kind == RuntimeCurveKind.CubicSpline)
                secondDerivatives = ComputeSecondDerivatives(points);
        }
    }

    public double Apply(double value)
    {
        value = RemoveDeadzone(value);
        if (points.Length > 0)
            value = Interpolate(value);
        return Math.Clamp(curve.Invert ? -value : value, -1, 1);
    }

    private double RemoveDeadzone(double value)
    {
        if (value < curve.LowerDeadzone)
            return value <= curve.Minimum ? -1 : (value - curve.LowerDeadzone) / (curve.LowerDeadzone - curve.Minimum);
        if (value > curve.UpperDeadzone)
            return value >= curve.Maximum ? 1 : (value - curve.UpperDeadzone) / (curve.Maximum - curve.UpperDeadzone);
        return 0;
    }

    private double Interpolate(double value)
    {
        if (value <= points[0].X) return points[0].Y;
        if (value >= points[^1].X) return points[^1].Y;
        if (curve.Kind == RuntimeCurveKind.CubicBezier)
            return InterpolateBezier(value);

        int right = 1;
        while (points[right].X < value)
            right++;
        int left = right - 1;
        double width = points[right].X - points[left].X;
        double b = (value - points[left].X) / width;
        double a = 1 - b;
        double linear = points[left].Y * a + points[right].Y * b;
        if (secondDerivatives is null)
            return linear;
        return linear + width * width / 6 *
            ((a * a * a - a) * secondDerivatives[left] + (b * b * b - b) * secondDerivatives[right]);
    }

    private double InterpolateBezier(double value)
    {
        int i = 0;
        while (points[i + 3].X < value)
            i += 3;
        var p0 = points[i];
        var p1 = points[i + 1];
        var p2 = points[i + 2];
        var p3 = points[i + 3];
        double low = 0;
        double high = 1;
        for (int iteration = 0; iteration < 24; iteration++)
        {
            double mid = (low + high) / 2;
            if (Bezier(p0.X, p1.X, p2.X, p3.X, mid) < value) low = mid;
            else high = mid;
        }
        return Bezier(p0.Y, p1.Y, p2.Y, p3.Y, (low + high) / 2);
    }

    private static double Bezier(double a, double b, double c, double d, double t)
    {
        double s = 1 - t;
        return a * s * s * s + 3 * b * s * s * t + 3 * c * s * t * t + d * t * t * t;
    }

    private static double[] ComputeSecondDerivatives(RuntimeCurvePoint[] points)
    {
        var derivatives = new double[points.Length];
        var ratios = new double[points.Length];
        for (int i = 1; i < points.Length - 1; i++)
        {
            double left = points[i].X - points[i - 1].X;
            double right = points[i + 1].X - points[i].X;
            double slopeChange = (points[i + 1].Y - points[i].Y) / right - (points[i].Y - points[i - 1].Y) / left;
            double diagonal = 2 * (left + right) - left * ratios[i - 1];
            ratios[i] = right / diagonal;
            derivatives[i] = (6 * slopeChange - left * derivatives[i - 1]) / diagonal;
        }
        for (int i = points.Length - 2; i > 0; i--)
            derivatives[i] -= ratios[i] * derivatives[i + 1];
        return derivatives;
    }

    private static bool ValidValue(double value) => value is >= -1 and <= 1;
}
