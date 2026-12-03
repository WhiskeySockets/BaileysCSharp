using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Signal.LibSignal;
using System.Text.Json.Serialization;

namespace BaileysCSharp.Core.Signal.LibSignal
{
    //SessionRecord
    [FolderPrefix("session")]
    public class SessionRecord
    {
        private const int CLOSED_SESSIONS_MAX = 40;

        [JsonPropertyName("_sessions")]
        public Dictionary<string, Session> Sessions { get; set; }


        [JsonPropertyName("version")]
        public string Version { get; set; }

        public SessionRecord()
        {
            Sessions = new Dictionary<string, Session>();
            Version = "v1";
        }

        public Session? GetSession(string key)
        {
            if (Sessions.TryGetValue(key, out var value))
            {
                if (value.IndexInfo.BaseKeyType == BaseKeyType.OURS)
                {
                    throw new SessionError("Tried to lookup a session using our basekey");
                }
                return value;
            }
            return null;
        }

        public Session? GetOpenSession()
        {
            foreach (var kvp in Sessions)
            {
                if (!IsClosed(kvp.Value))
                    return kvp.Value;
            }
            return null;
        }

        public void CloseSession(Session session)
        {
            if (!IsClosed(session))
            {
                session.IndexInfo.Closed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
        }

        public bool IsClosed(Session session)
        {
            return session.IndexInfo.Closed != -1;
        }

        internal void SetSession(Session session)
        {
            Sessions[session.IndexInfo.BaseKey.ToBase64()] = session;
        }

        public bool HaveOpenSession()
        {
            var open = GetOpenSession();
            return open != null && open.RegistrationId != 0;
        }

        internal void RemoveOldSessions()
        {
            while (Sessions.Count > CLOSED_SESSIONS_MAX)
            {
                string? oldestKey = null;
                Session? oldestSession = null;
                foreach (var kvp in Sessions)
                {
                    if (kvp.Value.IndexInfo.Closed != -1 &&
                        (oldestSession == null || kvp.Value.IndexInfo.Closed < oldestSession.IndexInfo.Closed))
                    {
                        oldestKey = kvp.Key;
                        oldestSession = kvp.Value;
                    }
                }
                if (oldestKey == null)
                {
                    throw new SessionError("Corrupt sessions object");
                }
                Sessions.Remove(oldestKey);
            }
        }

        internal List<Session> GetSessions()
        {
            return Sessions.Values.OrderByDescending(x => x.IndexInfo.Used).ToList();
        }
    }
}
