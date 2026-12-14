#region

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

#endregion

namespace Mehrak.Application.Zzz;

internal static partial class StatUtils
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string GetStatAssetName(string statName)
    {
        return DamageBonusRegex().Replace(statName, "").Replace("Base ", "").Replace(' ', '_').TrimEnd()
            .ToLowerInvariant();
    }

    [GeneratedRegex(@"\sDMG\sBonus")]
    private static partial Regex DamageBonusRegex();
}
