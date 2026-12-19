using System;
using System.Collections.Generic;

namespace RandomMap.Generation
{
    public sealed partial class TerrainGenerator
    {
        /// <summary>Distance from a point to a planned net's polyline, and that net's height there.</summary>
        private static float DistanceTo(PlannedNet net, float x, float z, out float y)
        {
            float best = float.MaxValue;
            y = 0f;
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float d = PointSegmentDistance(x, z, net.m_X[i], net.m_Z[i], net.m_X[i + 1], net.m_Z[i + 1]);
                if (d < best)
                {
                    best = d;
                    y = 0.5f * (net.m_Y[i] + net.m_Y[i + 1]);
                }
            }
            return best;
        }

        /// <summary>Where the railway crosses the avenue it goes over it on a bridge 9 m up, with embankment ramps.</summary>
        private void LiftOverCrossings(PlannedNet rail, PlannedNet road)
        {
            if (road == null)
            {
                return;
            }
            int count = rail.Count;
            var along = new float[count];
            var y = new float[count];
            var ground = new float[count];
            var crossings = new List<float>();
            float meet = -1f;
            for (int i = 0; i < count; i++)
            {
                along[i] = i == 0 ? 0f : along[i - 1] + Dist(rail.m_X[i - 1], rail.m_Z[i - 1], rail.m_X[i], rail.m_Z[i]);
                y[i] = rail.m_Y[i];
                ground[i] = rail.m_Y[i] - rail.m_Elevation[i];
                if (meet < 0f && DistanceTo(road, rail.m_X[i], rail.m_Z[i], out _) < kRoadCrossNear)
                {
                    meet = along[i];
                }
            }
            // Where the centre lines cross, with the heights there (sparse points can both miss the road at a slant).
            for (int i = 0; i + 1 < count; i++)
            {
                for (int j = 0; j + 1 < road.Count; j++)
                {
                    if (!SegmentIntersection(rail.m_X[i], rail.m_Z[i], rail.m_X[i + 1], rail.m_Z[i + 1],
                            road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1], out float px, out float pz))
                    {
                        continue;
                    }
                    float segLen = Math.Max(1e-3f, along[i + 1] - along[i]);
                    float t = Dist(rail.m_X[i], rail.m_Z[i], px, pz) / segLen;
                    float roadLen = Math.Max(1e-3f, Dist(road.m_X[j], road.m_Z[j], road.m_X[j + 1], road.m_Z[j + 1]));
                    float u = Dist(road.m_X[j], road.m_Z[j], px, pz) / roadLen;
                    float railY = y[i] + (y[i + 1] - y[i]) * t;
                    float roadY = road.m_Y[j] + (road.m_Y[j + 1] - road.m_Y[j]) * u;
                    if (meet < 0f)
                    {
                        meet = along[i] + segLen * t;
                    }
                    // Only what the profile left too close to the road (it already passes 9 m over or 12 m under).
                    if (railY > roadY - kRoadCrossUnder && railY < roadY + kRoadCrossOver)
                    {
                        crossings.Add(along[i] + segLen * t);
                        y[i] = Math.Max(y[i], roadY + kRoadCrossOver);
                        y[i + 1] = Math.Max(y[i + 1], roadY + kRoadCrossOver);
                    }
                }
            }
            if (meet < 0f)
            {
                // No crossing, but a bridge beside the avenue (over a river) can still put a pillar on it.
                MovePillarsOffRoad(rail, road);
                return;
            }
            // Keep the deck level over the road for 150 m either side, then let the grade limit make the ramps.
            for (int i = 0; i < count; i++)
            {
                foreach (float c in crossings)
                {
                    if (Math.Abs(along[i] - c) < 150f)
                    {
                        int k = IndexAt(along, c);
                        y[i] = Math.Max(y[i], y[k]);
                    }
                }
            }
            if (crossings.Count > 0)
            {
                ClampGradeUp(y, along, kRailMaxGrade);
            }
            int raised = 0;
            for (int i = 0; i < count; i++)
            {
                rail.m_Y[i] = y[i];
                rail.m_Elevation[i] = y[i] - ground[i];
                float e = rail.m_Elevation[i];
                float distRoad = DistanceTo(road, rail.m_X[i], rail.m_Z[i], out float roadY);
                float cutElev = (y[i] - m_Req.m_SeaLevel < 1.5f || distRoad < 60f) ? kModeSeaCutElev : kModeCutElev;
                rail.m_Mode[i] = rail.m_OverRiver[i] || e > kModeBridgeElev ? (sbyte)1 : e < cutElev ? (sbyte)-1 : (sbyte)0;
                // Beside the avenue and well above it (the crossing's ramps) the railway is a viaduct, not an
                // embankment.
                if (rail.m_Mode[i] == 0 && distRoad < 80f && y[i] - roadY > 3f)
                {
                    rail.m_Mode[i] = 1;
                    raised++;
                }
            }
            if (raised > 0)
            {
                Log($"railway on viaduct beside the avenue at {raised} point(s)");
            }
            if (crossings.Count > 0)
            {
                Log($"railway lifted over the avenue at {crossings.Count} point(s)");
            }

            if (MovePillarsOffRoad(rail, road) > 0)
            {
                // Dropped points (pillar-fallback) shifted the indices: the distances along the line again.
                along = new float[rail.Count];
                for (int i = 1; i < rail.Count; i++)
                {
                    along[i] = along[i - 1] + Dist(rail.m_X[i - 1], rail.m_Z[i - 1], rail.m_X[i], rail.m_Z[i]);
                }
            }
            int at = IndexAt(along, meet);
            m_Out.m_RailCrossing = new[] { rail.m_X[at], rail.m_Z[at] };
        }

        /// <summary>
        /// Every railway point in the air gets a pillar, and one can land on the avenue. Such points slide along the
        /// line, whichever way clears the road sooner, until 32 m from its centre line (the avenue is ~40 m wide).
        /// </summary>
        private int MovePillarsOffRoad(PlannedNet rail, PlannedNet road)
        {
            int count = rail.Count;
            int moved = 0, dropped = 0;
            for (int i = 1; i < count - 1; i++)
            {
                if (rail.m_Mode[i] != 1 || DistanceTo(road, rail.m_X[i], rail.m_Z[i], out _) >= kPillarClear)
                {
                    continue;
                }
                float dx = rail.m_X[i + 1] - rail.m_X[i - 1], dz = rail.m_Z[i + 1] - rail.m_Z[i - 1];
                float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                dx /= l;
                dz /= l;
                // Up to 70 % of the way to the next point either side (a 45 degree crossing needs ~45 m).
                float segAhead = Dist(rail.m_X[i], rail.m_Z[i], rail.m_X[i + 1], rail.m_Z[i + 1]);
                float segBack = Dist(rail.m_X[i], rail.m_Z[i], rail.m_X[i - 1], rail.m_Z[i - 1]);
                float roomAhead = 0.7f * segAhead;
                float roomBack = 0.7f * segBack;
                float best = float.NaN;
                for (float shift = 8f; shift <= Math.Max(roomAhead, roomBack) && float.IsNaN(best); shift += 4f)
                {
                    foreach (float sign in kSlideSigns)
                    {
                        if (shift <= (sign > 0f ? roomAhead : roomBack)
                            && DistanceTo(road, rail.m_X[i] + sign * shift * dx, rail.m_Z[i] + sign * shift * dz, out _) >= kPillarClear)
                        {
                            best = sign * shift;
                            break;
                        }
                    }
                }
                if (float.IsNaN(best))
                {
                    // Pillar-fallback: no slide clears the avenue (70 % of the gap), so drop the point and let the span between its
                    // neighbours carry the deck, if that span still clears the avenue vertically.
                    if (SpanClearsRoad(rail, road, i - 1, i + 1))
                    {
                        rail.m_X.RemoveAt(i);
                        rail.m_Z.RemoveAt(i);
                        rail.m_Y.RemoveAt(i);
                        rail.m_Elevation.RemoveAt(i);
                        rail.m_Mode.RemoveAt(i);
                        rail.m_UnderSea.RemoveAt(i);
                        rail.m_OverRiver.RemoveAt(i);
                        if (rail.m_NaturalGround != null && i < rail.m_NaturalGround.Count)
                        {
                            rail.m_NaturalGround.RemoveAt(i);
                        }
                        count--;
                        i--;
                        dropped++;
                    }
                    continue;
                }
                rail.m_X[i] += best * dx;
                rail.m_Z[i] += best * dz;
                if (best > 0f && segAhead > 1e-3f)
                {
                    rail.m_Y[i] += (rail.m_Y[i + 1] - rail.m_Y[i]) * Math.Min(1f, best / segAhead);
                }
                else if (best < 0f && segBack > 1e-3f)
                {
                    rail.m_Y[i] += (rail.m_Y[i - 1] - rail.m_Y[i]) * Math.Min(1f, -best / segBack);
                }
                rail.m_Elevation[i] = rail.m_Y[i] - m_Req.m_SeaLevel - PlanGround(rail.m_X[i], rail.m_Z[i]);
                if (rail.m_NaturalGround != null && i < rail.m_NaturalGround.Count)
                {
                    rail.m_NaturalGround[i] = NaturalCtrlHeight(rail.m_X[i], rail.m_Z[i]) + m_Req.m_SeaLevel;
                }
                moved++;
            }
            if (moved > 0)
            {
                Log($"moved {moved} railway pillar point(s) off the avenue");
            }
            if (dropped > 0)
            {
                Log($"dropped {dropped} railway pillar point(s) beside the avenue (longer span)");
            }
            return dropped;
        }

        /// <summary>
        /// Whether the straight span from rail point a to rail point b (the points between them removed) keeps 7 m or more
        /// vertically from every avenue segment it crosses (the sweep's level-crossing test flags under 6 m).
        /// </summary>
        private static bool SpanClearsRoad(PlannedNet rail, PlannedNet road, int a, int b)
        {
            float ax = rail.m_X[a], az = rail.m_Z[a], bx = rail.m_X[b] - ax, bz = rail.m_Z[b] - az;
            for (int j = 0; j + 1 < road.Count; j++)
            {
                float cx = road.m_X[j], cz = road.m_Z[j], dx = road.m_X[j + 1] - cx, dz = road.m_Z[j + 1] - cz;
                if (!SegmentIntersection(ax, az, ax + bx, az + bz, cx, cz, cx + dx, cz + dz, out _, out _))
                {
                    continue;
                }
                float den = bx * dz - bz * dx;
                float t = Clamp(((cx - ax) * dz - (cz - az) * dx) / den, 0f, 1f);
                float u = Clamp(((cx - ax) * bz - (cz - az) * bx) / den, 0f, 1f);
                float dy = rail.m_Y[a] + (rail.m_Y[b] - rail.m_Y[a]) * t - (road.m_Y[j] + (road.m_Y[j + 1] - road.m_Y[j]) * u);
                if (Math.Abs(dy) < 7f)
                {
                    return false;
                }
            }
            return true;
        }

        private const float kPillarClear = 32f;

        private static int IndexAt(float[] along, float s)
        {
            int k = 0;
            while (k < along.Length - 1 && along[k] < s)
            {
                k++;
            }
            return k;
        }

        /// <summary>Grade limit that only raises points (ramps up to a bridge, never lowering the bridge).</summary>
        private static void ClampGradeUp(float[] y, float[] along, float grade)
        {
            for (int i = 1; i < y.Length; i++)
            {
                y[i] = Math.Max(y[i], y[i - 1] - grade * (along[i] - along[i - 1]));
            }
            for (int i = y.Length - 2; i >= 0; i--)
            {
                y[i] = Math.Max(y[i], y[i + 1] - grade * (along[i + 1] - along[i]));
            }
        }

        /// <summary>Moves power-line nodes (pylons) that would stand on a road or track 40 m along the line (or along the map edge for the outside-connection endpoint).</summary>
        private void KeepPylonsOffNets(PlannedNet power)
        {
            int moved = 0;
            for (int i = 0; i < power.Count; i++)
            {
                foreach (PlannedNet other in m_Out.m_Planned)
                {
                    if (other.m_Kind != PlannedKind.Road && other.m_Kind != PlannedKind.Rail)
                    {
                        continue;
                    }
                    if (DistanceTo(other, power.m_X[i], power.m_Z[i], out _) < 35f)
                    {
                        if (i == power.Count - 1 && Math.Abs(Math.Abs(power.m_X[i]) - kHalf) < 1f)
                        {
                            // Keep the outside-connection node pinned to the East/West edge; slide tangentially away.
                            float zPlus = Clamp(power.m_Z[i] + 40f, -kHalf + 60f, kHalf - 60f);
                            float zMinus = Clamp(power.m_Z[i] - 40f, -kHalf + 60f, kHalf - 60f);
                            power.m_Z[i] = DistanceTo(other, power.m_X[i], zPlus, out _) >= DistanceTo(other, power.m_X[i], zMinus, out _) ? zPlus : zMinus;
                        }
                        else if (i == power.Count - 1 && Math.Abs(Math.Abs(power.m_Z[i]) - kHalf) < 1f)
                        {
                            // Keep the outside-connection node pinned to the North/South edge; slide tangentially away.
                            float xPlus = Clamp(power.m_X[i] + 40f, -kHalf + 60f, kHalf - 60f);
                            float xMinus = Clamp(power.m_X[i] - 40f, -kHalf + 60f, kHalf - 60f);
                            power.m_X[i] = DistanceTo(other, xPlus, power.m_Z[i], out _) >= DistanceTo(other, xMinus, power.m_Z[i], out _) ? xPlus : xMinus;
                        }
                        else
                        {
                            int next = Math.Min(power.Count - 1, i + 1);
                            int prev = Math.Max(0, i - 1);
                            float dx = power.m_X[next] - power.m_X[prev], dz = power.m_Z[next] - power.m_Z[prev];
                            float l = Math.Max(1f, (float)Math.Sqrt(dx * dx + dz * dz));
                            float ux = dx / l * 40f, uz = dz / l * 40f;
                            float px1 = Clamp(power.m_X[i] + ux, -kHalf + 60f, kHalf - 60f);
                            float pz1 = Clamp(power.m_Z[i] + uz, -kHalf + 60f, kHalf - 60f);
                            float px2 = Clamp(power.m_X[i] - ux, -kHalf + 60f, kHalf - 60f);
                            float pz2 = Clamp(power.m_Z[i] - uz, -kHalf + 60f, kHalf - 60f);
                            if (DistanceTo(other, px1, pz1, out _) >= DistanceTo(other, px2, pz2, out _))
                            {
                                power.m_X[i] = px1;
                                power.m_Z[i] = pz1;
                            }
                            else
                            {
                                power.m_X[i] = px2;
                                power.m_Z[i] = pz2;
                            }
                        }
                        float g = NaturalCtrlHeight(power.m_X[i], power.m_Z[i]);
                        power.m_Y[i] = g + m_Req.m_SeaLevel;
                        power.m_Elevation[i] = 0f;
                        if (i < power.m_NaturalGround.Count)
                        {
                            power.m_NaturalGround[i] = g + m_Req.m_SeaLevel;
                        }
                        moved++;
                    }
                }
            }
            if (moved > 0)
            {
                Log($"moved {moved} pylon point(s) off roads and tracks");
            }
        }

        private static void Chaikin(List<float> xs, List<float> zs)
        {
            if (xs.Count < 3)
            {
                return;
            }
            var nx = new List<float> { xs[0] };
            var nz = new List<float> { zs[0] };
            for (int i = 0; i < xs.Count - 1; i++)
            {
                nx.Add(0.75f * xs[i] + 0.25f * xs[i + 1]);
                nz.Add(0.75f * zs[i] + 0.25f * zs[i + 1]);
                nx.Add(0.25f * xs[i] + 0.75f * xs[i + 1]);
                nz.Add(0.25f * zs[i] + 0.75f * zs[i + 1]);
            }
            nx.Add(xs[xs.Count - 1]);
            nz.Add(zs[zs.Count - 1]);
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
        }

        private static void Resample(List<float> xs, List<float> zs, float spacing)
        {
            if (xs.Count < 2)
            {
                return;
            }
            float total = 0f;
            for (int i = 1; i < xs.Count; i++)
            {
                total += Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
            }
            // A net is at most a few tens of km; a broken line (NaN or runaway coordinates) must not become millions of
            // points.
            if (float.IsNaN(total) || float.IsInfinity(total))
            {
                total = 0f;
            }
            int pieces = Math.Max(1, Math.Min(4000, (int)Math.Round(total / spacing)));
            float step = total / pieces;
            var nx = new List<float> { xs[0] };
            var nz = new List<float> { zs[0] };
            float want = step, acc = 0f;
            for (int i = 1; i < xs.Count && nx.Count < pieces; i++)
            {
                float d = Dist(xs[i - 1], zs[i - 1], xs[i], zs[i]);
                if (d < 1e-6f)
                {
                    continue;
                }
                while (acc + d >= want && nx.Count < pieces)
                {
                    float t = (want - acc) / d;
                    nx.Add(xs[i - 1] + (xs[i] - xs[i - 1]) * t);
                    nz.Add(zs[i - 1] + (zs[i] - zs[i - 1]) * t);
                    want += step;
                }
                acc += d;
            }
            nx.Add(xs[xs.Count - 1]);
            nz.Add(zs[zs.Count - 1]);
            xs.Clear();
            xs.AddRange(nx);
            zs.Clear();
            zs.AddRange(nz);
        }

        private static void Smooth(float[] v, float[] along, float window)
        {
            var copy = (float[])v.Clone();
            int lo = 0, hi = 0;
            double sum = 0;
            for (int i = 0; i < v.Length; i++)
            {
                while (hi < v.Length && along[hi] <= along[i] + window)
                {
                    sum += copy[hi++];
                }
                while (along[lo] < along[i] - window)
                {
                    sum -= copy[lo++];
                }
                v[i] = (float)(sum / (hi - lo));
            }
        }

        private static void ClampGrade(float[] y, float[] along, float grade)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 1; i < y.Length; i++)
                {
                    float d = along[i] - along[i - 1];
                    y[i] = Math.Min(Math.Max(y[i], y[i - 1] - grade * d), y[i - 1] + grade * d);
                }
                for (int i = y.Length - 2; i >= 0; i--)
                {
                    float d = along[i + 1] - along[i];
                    y[i] = Math.Min(Math.Max(y[i], y[i + 1] - grade * d), y[i + 1] + grade * d);
                }
            }
        }

        /// <summary>Planned nets become fitting constraints, like the base map's nets used to be.</summary>
        private void AddConstraints(PlannedNet net)
        {
            if (net.m_Kind == PlannedKind.Power)
            {
                return;
            }
            float halfWidth = net.m_Kind == PlannedKind.Road ? 16f : net.m_Kind == PlannedKind.Rail ? 6f : 40f;
            net.m_Covered = new bool[net.Count];
            for (int i = 0; i + 1 < net.Count; i++)
            {
                float e = 0.5f * (net.m_Elevation[i] + net.m_Elevation[i + 1]);
                float cover = 0f;
                ConstraintKind kind;
                if (net.m_Kind == PlannedKind.Ship) kind = ConstraintKind.Water;
                else if (net.m_UnderSea[i] || net.m_UnderSea[i + 1])
                {
                    kind = ConstraintKind.Tunnel;
                    cover = 10f;
                }
                // Both endpoints must be elevated: a 1->0 abutment segment stays Ground so terrain meets the bridge end cleanly
                // instead of carving an 8 m cap pit under the landing (D20 tested: worsened road/rail bridges and dug below sea).
                else if (net.m_Mode[i] == 1 && net.m_Mode[i + 1] == 1) kind = ConstraintKind.Elevated;
                // Land tunnels rely solely on existing Stage-A rock cover (<= -12 m, ZERO terrain lifting; cover stays 0).
                else if (e <= Cs2Contract.kTunnelThreshold) kind = ConstraintKind.Tunnel;
                else if (net.m_Mode[i] == -1 || net.m_Mode[i + 1] == -1) kind = ConstraintKind.Cut;
                else kind = ConstraintKind.Ground;
                if (kind == ConstraintKind.Tunnel)
                {
                    net.m_Covered[i] = net.m_Covered[i + 1] = true;
                }
                m_Req.m_Constraints.Add(new Constraint
                {
                    m_Kind = kind,
                    m_X0 = net.m_X[i], m_Z0 = net.m_Z[i], m_Y0 = net.m_Y[i],
                    m_X1 = net.m_X[i + 1], m_Z1 = net.m_Z[i + 1], m_Y1 = net.m_Y[i + 1],
                    m_HalfWidth = halfWidth,
                    m_Cover = cover,
                });
            }
        }

        private static readonly float[] kSlideSigns = { 1f, -1f };

        private static float Dist(float x0, float z0, float x1, float z1)
        {
            float dx = x1 - x0, dz = z1 - z0;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        private static float Length(PlannedNet net)
        {
            float l = 0f;
            for (int i = 1; i < net.Count; i++)
            {
                l += Dist(net.m_X[i - 1], net.m_Z[i - 1], net.m_X[i], net.m_Z[i]);
            }
            return l;
        }

        private static int CountMode(PlannedNet net, int mode)
        {
            int c = 0;
            foreach (sbyte m in net.m_Mode)
            {
                if (m == mode) c++;
            }
            return c;
        }
    }
}
