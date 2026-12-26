using System;
using System.Collections.Generic;
using System.Linq;

namespace IntercomRecorder
{
    // What the pages of the main window share: configuration, cameras with their data,
    // learned persons and vehicles, the archive and navigation between pages.
    internal sealed class Workspace
    {
        public Func<AppConfig> Config;
        public Func<List<CameraData>> Cameras;
        public IdentityStore Identities;
        public EventArchive Archive;
        public ViewSettings View;
        public Action<string> Status;
        // Opens the event page with one event selected (camera id, event id).
        public Action<string, string> ShowEvent;
        // Opens the event page with all events of one person or vehicle.
        public Action<string> ShowIdentityEvents;
        // Opens the analysis page on a tab (0 activity, 1 dwell, 2 persons/vehicles, 3 arrivals, 4 plates).
        public Action<int, string> ShowAnalysis;
        public event Action DataChanged;

        public void RaiseDataChanged()
        {
            Action handler = DataChanged;
            if (handler != null) handler();
        }

        public CameraData Camera(string id) { return Cameras().FirstOrDefault(c => c.Camera.Id == id); }

        // Events of all or one camera in a period, newest first.
        public List<CameraRecord> Events(DateTime fromUtc, DateTime toUtc, string cameraId = null)
        {
            List<CameraRecord> result = new List<CameraRecord>();
            foreach (CameraData c in Cameras())
            {
                if (cameraId != null && c.Camera.Id != cameraId) continue;
                foreach (EventRecord r in c.Analytics.Events.Query(fromUtc, toUtc))
                    result.Add(new CameraRecord { CameraName = c.Camera.Name, CameraId = c.Camera.Id, Record = r });
            }
            return result.OrderByDescending(r => r.Record.TimeUtc).ToList();
        }
    }
}
