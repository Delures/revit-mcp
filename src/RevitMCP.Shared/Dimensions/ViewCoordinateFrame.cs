using System;
using System.Collections.Generic;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Dimensions
{
    /// <summary>
    /// Orthonormal view coordinate frame in millimeters (works uniformly on plans, sections, elevations, and drafting views).
    /// U runs along RightDirection, V runs along UpDirection, and ViewDirection is the plane normal.
    /// </summary>
    public sealed class ViewCoordinateFrame
    {
        public TransformPoint3D OriginMm { get; }
        public TransformPoint3D Right { get; }
        public TransformPoint3D Up { get; }
        public TransformPoint3D ViewDir { get; }

        public ViewCoordinateFrame(
            TransformPoint3D originMm,
            TransformPoint3D right,
            TransformPoint3D up,
            TransformPoint3D viewDir)
        {
            OriginMm = originMm ?? throw new ArgumentNullException(nameof(originMm));
            Right = Normalize(right ?? throw new ArgumentNullException(nameof(right)));
            Up = Normalize(up ?? throw new ArgumentNullException(nameof(up)));
            ViewDir = Normalize(viewDir ?? throw new ArgumentNullException(nameof(viewDir)));
        }

        public static ViewCoordinateFrame PlanXY(double elevationMm = 0)
        {
            return new ViewCoordinateFrame(
                new TransformPoint3D(0, 0, elevationMm),
                new TransformPoint3D(1, 0, 0),
                new TransformPoint3D(0, 1, 0),
                new TransformPoint3D(0, 0, 1));
        }

        public UvPointMm WorldToUvMm(double xMm, double yMm, double zMm)
        {
            double dx = xMm - OriginMm.X;
            double dy = yMm - OriginMm.Y;
            double dz = zMm - OriginMm.Z;

            double u = Dot(dx, dy, dz, Right.X, Right.Y, Right.Z);
            double v = Dot(dx, dy, dz, Up.X, Up.Y, Up.Z);
            return new UvPointMm(Math.Round(u, 3), Math.Round(v, 3));
        }

        public UvPointMm WorldToUvMm(TransformPoint3D pointMm)
        {
            if (pointMm == null) throw new ArgumentNullException(nameof(pointMm));
            return WorldToUvMm(pointMm.X, pointMm.Y, pointMm.Z);
        }

        public TransformPoint3D UvToWorldMm(double uMm, double vMm)
        {
            return new TransformPoint3D(
                OriginMm.X + uMm * Right.X + vMm * Up.X,
                OriginMm.Y + uMm * Right.Y + vMm * Up.Y,
                OriginMm.Z + uMm * Right.Z + vMm * Up.Z);
        }

        public TransformPoint3D UvToWorldMm(UvPointMm uv)
        {
            if (uv == null) throw new ArgumentNullException(nameof(uv));
            return UvToWorldMm(uv.U, uv.V);
        }

        public TransformPoint3D ProjectToViewPlaneMm(double xMm, double yMm, double zMm)
        {
            double dx = xMm - OriginMm.X;
            double dy = yMm - OriginMm.Y;
            double dz = zMm - OriginMm.Z;
            double dist = Dot(dx, dy, dz, ViewDir.X, ViewDir.Y, ViewDir.Z);

            return new TransformPoint3D(
                xMm - dist * ViewDir.X,
                yMm - dist * ViewDir.Y,
                zMm - dist * ViewDir.Z);
        }

        public TransformPoint3D ProjectToViewPlaneMm(TransformPoint3D pointMm)
        {
            if (pointMm == null) throw new ArgumentNullException(nameof(pointMm));
            return ProjectToViewPlaneMm(pointMm.X, pointMm.Y, pointMm.Z);
        }

        public UvBoxMm? WorldToUvBoxMm(IEnumerable<TransformPoint3D> pointsMm)
        {
            if (pointsMm == null) return null;

            double minU = double.MaxValue;
            double minV = double.MaxValue;
            double maxU = double.MinValue;
            double maxV = double.MinValue;
            bool any = false;

            foreach (var p in pointsMm)
            {
                if (p == null) continue;
                var uv = WorldToUvMm(p);
                if (uv.U < minU) minU = uv.U;
                if (uv.V < minV) minV = uv.V;
                if (uv.U > maxU) maxU = uv.U;
                if (uv.V > maxV) maxV = uv.V;
                any = true;
            }

            if (!any) return null;

            return new UvBoxMm
            {
                MinU = Math.Round(minU, 2),
                MinV = Math.Round(minV, 2),
                MaxU = Math.Round(maxU, 2),
                MaxV = Math.Round(maxV, 2)
            };
        }

        public UvBoxMm? WorldAabbToUvBoxMm(TransformPoint3D minMm, TransformPoint3D maxMm)
        {
            if (minMm == null || maxMm == null) return null;

            var corners = new[]
            {
                new TransformPoint3D(minMm.X, minMm.Y, minMm.Z),
                new TransformPoint3D(minMm.X, minMm.Y, maxMm.Z),
                new TransformPoint3D(minMm.X, maxMm.Y, minMm.Z),
                new TransformPoint3D(minMm.X, maxMm.Y, maxMm.Z),
                new TransformPoint3D(maxMm.X, minMm.Y, minMm.Z),
                new TransformPoint3D(maxMm.X, minMm.Y, maxMm.Z),
                new TransformPoint3D(maxMm.X, maxMm.Y, minMm.Z),
                new TransformPoint3D(maxMm.X, maxMm.Y, maxMm.Z)
            };

            return WorldToUvBoxMm(corners);
        }

        public ViewFrameInfo ToInfo(UvBoxMm? cropUvMm = null)
        {
            return new ViewFrameInfo
            {
                OriginMm = new TransformPoint3D(Math.Round(OriginMm.X, 2), Math.Round(OriginMm.Y, 2), Math.Round(OriginMm.Z, 2)),
                RightDirection = new TransformPoint3D(Math.Round(Right.X, 6), Math.Round(Right.Y, 6), Math.Round(Right.Z, 6)),
                UpDirection = new TransformPoint3D(Math.Round(Up.X, 6), Math.Round(Up.Y, 6), Math.Round(Up.Z, 6)),
                ViewDirection = new TransformPoint3D(Math.Round(ViewDir.X, 6), Math.Round(ViewDir.Y, 6), Math.Round(ViewDir.Z, 6)),
                CropUvMm = cropUvMm
            };
        }

        /// <summary>
        /// Classifies a datum plane's orientation on a view from its normalized normal components
        /// along RightDirection (U) and UpDirection (V).
        /// A vertical datum line on the view has its normal along RightDirection (constant U);
        /// a horizontal datum line has its normal along UpDirection (constant V).
        /// </summary>
        public static (string Orientation, string? CoordAxis) ClassifyPlaneOrientation(
            double normalDotRight,
            double normalDotUp,
            double tolerance = 0.02)
        {
            if (Math.Abs(normalDotRight) >= 1.0 - tolerance)
            {
                return ("vertical", "U");
            }
            if (Math.Abs(normalDotUp) >= 1.0 - tolerance)
            {
                return ("horizontal", "V");
            }
            return ("angled", null);
        }

        public static double Dot(double ax, double ay, double az, double bx, double by, double bz)
            => ax * bx + ay * by + az * bz;

        public static TransformPoint3D Normalize(TransformPoint3D v)
        {
            double len = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            if (len < 1e-12) throw new ArgumentException("Direction vector cannot have zero length.");
            return new TransformPoint3D(v.X / len, v.Y / len, v.Z / len);
        }
    }
}
