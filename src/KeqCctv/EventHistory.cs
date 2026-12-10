namespace KeqCctv;

internal sealed class EventHistory
{
    public const string AiPersonTopic = "YOLO26n";
    public const string RfDetrPersonTopic = "RF-DETR";
    private static readonly TimeSpan IdentityWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TimeWindow = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CrossSourceWindow = TimeSpan.FromSeconds(2);
    private readonly LinkedList<(Alarm Entry, DateTimeOffset RetainUntil)> recent = new();

    public void Load(IEnumerable<Alarm> entries, DateTimeOffset now)
    {
        recent.Clear();
        foreach (var entry in entries.OrderBy(e => e.ReceivedAt ?? e.Time))
        {
            var expires = (entry.ReceivedAt ?? entry.Time) + IdentityWindow;
            if (expires > now) recent.AddLast((entry, expires));
        }
        Trim(now);
    }

    public bool Accept(Alarm incoming, DateTimeOffset now)
    {
        Trim(now);
        foreach (var (previous, _) in recent)
        {
            if (previous.CameraId != incoming.CameraId || previous.Kind != incoming.Kind) continue;
            if (incoming.Kind == "Person" && IsAiPerson(previous.Topic) != IsAiPerson(incoming.Topic) &&
                (previous.Time - incoming.Time).Duration() <= CrossSourceWindow) return false;
            if (previous.Topic != incoming.Topic || previous.State != incoming.State ||
                !string.IsNullOrEmpty(previous.SourceToken) && !string.IsNullOrEmpty(incoming.SourceToken) &&
                previous.SourceToken != incoming.SourceToken) continue;
            if (!string.IsNullOrEmpty(previous.EventId) && !string.IsNullOrEmpty(incoming.EventId))
            {
                if (previous.EventId == incoming.EventId) return false;
                continue;
            }
            if ((previous.Time - incoming.Time).Duration() < TimeWindow) return false;
        }

        recent.AddLast((incoming, now + IdentityWindow));
        Trim(now);
        return true;
    }

    private static bool IsAiPerson(string topic) => topic is AiPersonTopic or RfDetrPersonTopic;

    private void Trim(DateTimeOffset now)
    {
        while (recent.First is { } head && (head.Value.RetainUntil <= now || recent.Count > 4096))
            recent.RemoveFirst();
    }
}
