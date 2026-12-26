using System;
using System.Collections.Generic;
using System.Linq;

namespace IntercomRecorder
{
    // One event together with its camera.
    internal sealed class EventRef
    {
        public CameraData Camera;
        public EventRecord Record;

        public EventFeatures Features() { return Camera.Analytics.Events.LoadFeatures(Record.Id); }
    }

    internal sealed class AssignResult
    {
        public string TargetId;
        public string TargetName;
        // Events that now belong to the target, including the ones of a taken-over entry.
        public int Assigned;
        // Further events the recognition assigned afterwards with what it learned.
        public int Rechecked;
        // Automatically learned entries that no longer had any event and were removed.
        public int Removed;
    }

    // Assignments by the user: which person or vehicle an event shows. Every assignment
    // teaches the recognition (confirmed features), removes what was wrongly learned from
    // the previous entry, and afterwards checks the stored events again.
    internal static class Learning
    {
        public static string IdentityKind(string eventKind)
        { return eventKind == EventKinds.Vehicle ? IdentityKinds.Vehicle : IdentityKinds.Person; }

        // targetId: existing person or vehicle; newName: a new one (an existing name means that
        // entry); neither: the events are no longer assigned. withOthers: when all events come
        // from the same automatically learned entry, its other events go along.
        public static AssignResult Assign(Workspace workspace, List<EventRef> events, string targetId, string newName,
            bool withOthers)
        {
            IdentityStore ids = workspace.Identities;
            AssignResult result = new AssignResult();
            if (events == null || events.Count == 0) return result;
            string kind = IdentityKind(events[0].Record.Kind);
            if (events.Any(e => IdentityKind(e.Record.Kind) != kind))
                throw new InvalidOperationException("Personen und Fahrzeuge bitte getrennt zuordnen.");
            if (!String.IsNullOrWhiteSpace(newName))
            {
                string existing = ids.FindByName(kind, newName);
                if (existing != null) { targetId = existing; newName = null; }
            }
            else newName = null;
            targetId = ids.Resolve(targetId);

            List<string> sources = events.Select(e => ids.Resolve(e.Record.IdentityId)).Distinct().ToList();
            string single = sources.Count == 1 ? sources[0] : null;
            IdentityInfo singleInfo = ids.Get(single);
            string target;
            if (withOthers && singleInfo != null && !singleInfo.Known && single != targetId && (targetId != null || newName != null))
            {
                // "Person 7 is Max": the whole learned entry is taken over.
                if (newName != null) { ids.Rename(single, newName); target = single; }
                else { ids.Merge(targetId, single); target = targetId; }
                foreach (EventRef e in events)
                {
                    ids.Teach(target, e.Features(), e.Record.TimeUtc, false);
                    e.Camera.Analytics.Events.SetIdentity(e.Record.Id, target, true);
                }
            }
            else
            {
                target = targetId;
                if (target == null && newName != null)
                    target = ids.CreateNamed(kind, newName, events.Min(e => e.Record.TimeUtc));
                foreach (EventRef e in events)
                {
                    string old = ids.Resolve(e.Record.IdentityId);
                    EventFeatures features = e.Features();
                    if (old != null && old != target) ids.Unlearn(old, features);
                    if (target != null) ids.Teach(target, features, e.Record.TimeUtc, old != target);
                    e.Camera.Analytics.Events.SetIdentity(e.Record.Id, target ?? "", true);
                }
            }
            result.TargetId = target;
            IdentityInfo info = ids.Get(target);
            result.TargetName = info == null ? null : info.Name;
            HashSet<string> affected = new HashSet<string>(sources.Where(s => s != null && s != target));
            result.Rechecked = Recheck(workspace, kind, affected);
            result.Removed = RemoveOrphans(workspace, affected);
            Dictionary<string, int> counts = Counts(workspace);
            int assigned;
            result.Assigned = target != null && counts.TryGetValue(target, out assigned) ? assigned : events.Count;
            workspace.RaiseDataChanged();
            if (workspace.Archive != null) workspace.Archive.RefreshDays(EventStore.HistoryDays);
            return result;
        }

        // Stored events of automatically learned or unassigned persons/vehicles that clearly
        // fit a known one are assigned to it. Assignments of the user are never changed.
        public static int Recheck(Workspace workspace, string kind)
        {
            HashSet<string> left = new HashSet<string>();
            int changed = Recheck(workspace, kind, left);
            RemoveOrphans(workspace, left);
            return changed;
        }

        // left: receives the entries that lost events.
        private static int Recheck(Workspace workspace, string kind, HashSet<string> left)
        {
            IdentityStore ids = workspace.Identities;
            string eventKind = kind == IdentityKinds.Vehicle ? EventKinds.Vehicle : EventKinds.Person;
            DateTime now = DateTime.UtcNow;
            int changed = 0;
            foreach (CameraData c in workspace.Cameras())
                foreach (EventRecord r in c.Analytics.Events.Query(now.AddDays(-EventStore.HistoryDays), now))
                {
                    if (r.Kind != eventKind || r.Manual || !r.Finished) continue;
                    string current = ids.Resolve(r.IdentityId);
                    IdentityInfo currentInfo = ids.Get(current);
                    if (currentInfo != null && currentInfo.Known) continue;
                    EventFeatures features = c.Analytics.Events.LoadFeatures(r.Id);
                    if (features == null || !features.HasFeatures) continue;
                    float score;
                    string best = ids.BestMatch(kind, features, true, out score);
                    IdentityInfo bestInfo = ids.Get(best);
                    if (best == null || best == current || bestInfo == null || !bestInfo.Known) continue;
                    if (current != null) { ids.Unlearn(current, features); left.Add(current); }
                    ids.Teach(best, null, r.TimeUtc, true);
                    c.Analytics.Events.SetIdentity(r.Id, best, false);
                    changed++;
                }
            return changed;
        }

        // Automatically learned entries without any event and without anything learned are removed.
        private static int RemoveOrphans(Workspace workspace, IEnumerable<string> candidates)
        {
            IdentityStore ids = workspace.Identities;
            Dictionary<string, int> counts = null;
            int removed = 0;
            foreach (string id in candidates.Distinct().ToList())
            {
                IdentityInfo info = ids.Get(id);
                if (info == null || info.Known) continue;
                if (counts == null) counts = Counts(workspace);
                if (counts.ContainsKey(info.Id)) continue;
                ids.Delete(info.Id);
                removed++;
            }
            return removed;
        }

        // Events of the stored days per person or vehicle.
        public static Dictionary<string, int> Counts(Workspace workspace)
        {
            DateTime now = DateTime.UtcNow;
            Dictionary<string, int> counts = new Dictionary<string, int>();
            foreach (CameraData c in workspace.Cameras())
                foreach (EventRecord r in c.Analytics.Events.Query(now.AddDays(-EventStore.HistoryDays), now))
                {
                    string id = workspace.Identities.Resolve(r.IdentityId);
                    if (id == null) continue;
                    int n;
                    counts.TryGetValue(id, out n);
                    counts[id] = n + 1;
                }
            return counts;
        }
    }
}
