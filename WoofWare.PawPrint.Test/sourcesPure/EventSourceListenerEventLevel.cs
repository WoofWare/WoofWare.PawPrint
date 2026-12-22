using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;

// Enabling an `EventSource` through an `EventListener` builds the source's manifest, which
// instantiates the `[Event]` attribute of each of its methods. `Level` and `Keywords` are
// enum-typed named arguments, and the listener's filter acts on what they were read as.

[EventSource(Name = "PawPrint-Test-Levels")]
sealed class LevelledSource : EventSource
{
    public static class Keywords
    {
        public const EventKeywords Wanted = (EventKeywords)0x1;
        public const EventKeywords Unwanted = (EventKeywords)0x2;
    }

    [Event(1, Level = EventLevel.Warning, Keywords = Keywords.Wanted)]
    public void Warned(int x) { WriteEvent(1, x); }

    [Event(2, Level = EventLevel.Verbose, Keywords = Keywords.Wanted)]
    public void TooVerbose(int x) { WriteEvent(2, x); }

    [Event(3, Level = EventLevel.Warning, Keywords = Keywords.Unwanted)]
    public void WrongKeyword(int x) { WriteEvent(3, x); }
}

sealed class Recorder : EventListener
{
    public readonly List<EventWrittenEventArgs> Seen = new List<EventWrittenEventArgs>();

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventSource.Name == "PawPrint-Test-Levels") Seen.Add(e);
    }
}

class Program
{
    static int Main()
    {
        using (var source = new LevelledSource())
        using (var listener = new Recorder())
        {
            if (source.ConstructionException != null) return 1;

            listener.EnableEvents(source, EventLevel.Warning, LevelledSource.Keywords.Wanted);

            source.Warned(5);
            source.TooVerbose(6);
            source.WrongKeyword(7);

            if (listener.Seen.Count != 1) return 2;
            var e = listener.Seen[0];
            if (e.EventId != 1) return 3;
            if (e.Level != EventLevel.Warning) return 4;
            if (e.EventName != "Warned") return 5;
            if (e.Payload == null || e.Payload.Count != 1 || (int)e.Payload[0] != 5) return 6;
            return 0;
        }
    }
}
