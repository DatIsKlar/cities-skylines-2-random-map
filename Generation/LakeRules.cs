using System;

namespace RandomMap.Generation
{
    /// <summary>The three ways water can stand in a hollow; each has its own limits (one place for all of them).</summary>
    internal enum LakeKind
    {
        /// <summary>A lake the river comes out of (hollow above its head, or one dug at its head).</summary>
        Head,
        /// <summary>A closed basin of the land (hydrology), kept as a lake when big and deep enough, up to a count.</summary>
        Basin,
        /// <summary>A bowl the river runs through: a lake at any size, 2 m deep, outside the count. Filled as a pit, the
        /// strip beside the channel (never filled) would stay far below the river's water: keep it.</summary>
        RiverBowl,
    }

    internal static class LakeRules
    {
        /// <summary>Smallest head lake: smaller ones never reach full depth under the soft edge.</summary>
        public const float kHeadMinArea = 50000f;
        /// <summary>Smallest pool kept in a head-lake-only basin (hydrology basin filter).</summary>
        public const float kHeadLakeOnlyMinArea = 30000f;

        public static float MinArea(LakeKind kind, StyleParams p) => kind switch
        {
            LakeKind.Head => kHeadMinArea,
            LakeKind.Basin => p.m_MinLakeArea,
            _ => 0f,
        };

        /// <summary>Head: 2 m more than the basin minimum, as the outlet cuts the rim 1-2 m and the hydrology fills
        /// shallower hollows.</summary>
        public static float MinDepth(LakeKind kind, StyleParams p) => kind switch
        {
            LakeKind.Head => p.m_MinLakeDepth + 2f,
            LakeKind.Basin => p.m_MinLakeDepth,
            _ => Math.Min(2f, p.m_MinLakeDepth),
        };

        /// <summary>How many lakes of the kind count against the style's limit (int.MaxValue: not limited).</summary>
        public static int MaxLakes(LakeKind kind, StyleParams p) => kind == LakeKind.Basin ? p.m_MaxLakes : int.MaxValue;

        public static bool Admits(LakeKind kind, StyleParams p, float area, float depth, int countSoFar)
            => countSoFar < MaxLakes(kind, p) && area >= MinArea(kind, p) && depth >= MinDepth(kind, p);
    }
}
