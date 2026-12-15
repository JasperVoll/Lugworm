using System;
using System.Collections.Generic;

namespace Lugworm.Core.Slicing
{
    /// <summary>Planar layer height schedule. Port of clay_core_v2 §8. The adaptive
    /// schedule is <see cref="OverhangAdaptiveLevels"/>.</summary>
    public static class Levels
    {
        public static List<double> Planar(double zmin, double zmax, double first, double layerH)
        {
            if (!(layerH > 0))
                throw new ArgumentOutOfRangeException(nameof(layerH),
                    $"layer height must be > 0 (got {layerH})");
            double z0 = zmin + (first > 0 ? first : 0.5 * layerH);
            // Same ceiling as adaptive slicing (OverhangAdaptiveLevels); checked before the
            // loop, which would otherwise allocate until memory runs out.
            if ((zmax - z0) / layerH > 100000)
                throw new InvalidOperationException(
                    "Planar slicing exceeds 100000 layers; increase the layer height or check the cone angle.");
            // z0 + k*h instead of z += h, which drifts by k ulps and decided by chance
            // whether a level lands on the top face (3 mm box at h = 0.3: yes, 30 mm: no).
            // A level within TopEps of zmax counts as on the top face and is not sliced.
            double top = zmax - TopEps(zmax);
            var levels = new List<double>();
            for (int k = 0; ; k++)
            {
                double z = z0 + k * layerH;
                if (!(z < top)) break;
                levels.Add(z);
            }
            return levels.Count > 0 ? levels : new List<double> { z0 };
        }

        /// <summary>Tolerance for "this level is on the top face": 1e-9 relative to the
        /// part's Z scale (1 nm for a part below 1 m). Round-off of a level sum is
        /// ~1e-16 relative, so this is ~1e6 ulps above it and still far below any
        /// printable layer height.</summary>
        internal static double TopEps(double zmax) => 1e-9 * Math.Max(1.0, Math.Abs(zmax));
    }
}
