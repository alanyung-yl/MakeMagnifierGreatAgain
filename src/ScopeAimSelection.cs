using System.Collections.Generic;

namespace MakeMagnifierGreatAgain
{
    internal static class ScopeAimSelection
    {
        // EFT's CurrentScope getter indexes element zero even when the list is
        // empty. Loading and weapon assembly can legitimately expose that state
        // to camera callbacks. Keep normal positive-index wrapping, but defer
        // selection until a non-negative index and a populated list exist.
        internal static T GetCurrent<T>(IReadOnlyList<T> aims, int aimIndex)
            where T : class
        {
            if (aims == null || aims.Count == 0 || aimIndex < 0)
            {
                return null;
            }

            return aims[aimIndex % aims.Count];
        }
    }
}
