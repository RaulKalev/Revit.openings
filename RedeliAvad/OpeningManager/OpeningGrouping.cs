using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RedeliAvad
{
    /// <summary>
    /// Collapses the round openings that were placed together on one tray × wall crossing into a single row,
    /// so a row of four sleeves reads as one opening in the manager. Actions on that row apply to every member.
    /// </summary>
    public static class OpeningGrouping
    {
        public static List<OpeningManagerItem> Collapse(IEnumerable<OpeningManagerItem> items)
        {
            var result = new List<OpeningManagerItem>();
            var groups = new Dictionary<string, List<OpeningManagerItem>>();
            var order = new Dictionary<int, string>();

            foreach (var it in items)
            {
                it.Members = null;
                var key = GroupKey(it);
                if (key == null) { result.Add(it); continue; }

                List<OpeningManagerItem> list;
                if (!groups.TryGetValue(key, out list))
                {
                    list = new List<OpeningManagerItem>();
                    groups[key] = list;
                    result.Add(null); // placeholder keeps the list order stable
                    order[result.Count - 1] = key;
                }
                list.Add(it);
            }

            for (int i = 0; i < result.Count; i++)
            {
                if (result[i] != null) continue;
                var members = groups[order[i]];
                // The row shows the member that needs attention most.
                var rep = members.OrderByDescending(m => (int)m.StatusSeverity).First();
                if (members.Count > 1)
                {
                    rep.Members = members;
                    rep.CanFix = members.Any(m => m.CanFix);
                }
                result[i] = rep;
            }
            return result;
        }

        private static string GroupKey(OpeningManagerItem it)
        {
            var spec = PlacementSpec.TryParse(it.Placement);
            if (spec == null || !spec.IsRound || spec.Count < 2) return null;
            if (string.IsNullOrEmpty(it.SourceUniqueId) || string.IsNullOrEmpty(it.HostUniqueId)) return null;
            return string.Join("|", it.SourceLinkUniqueId ?? "", it.SourceUniqueId, it.HostLinkUniqueId ?? "",
                it.HostUniqueId, spec.DiameterMm.ToString("0.#", CultureInfo.InvariantCulture),
                spec.Count.ToString(CultureInfo.InvariantCulture));
        }
    }
}
