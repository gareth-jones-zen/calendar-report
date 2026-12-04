using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CalendarDays;
using Tomlyn.Model;

namespace CalendarReport;

/// <summary>[slots]: how `slots` finds and sorts candidate times for a meeting (0.7.0). The labels come from a rule
/// list (<see cref="Rules"/>, default "slots"; the built-in list without one).</summary>
public sealed partial class SlotSettings
{
    private static readonly string[] Keys =
        ["rules", "hours", "lunch", "step_minutes", "max_candidates", "per_day", "clean_extra", "past_by_days", "org_domain",
         "rooms", "room_list", "room_floors", "room_prefer"];

    private static readonly string[] RoomKeys = ["name", "address", "capacity", "floor", "priority"];

    /// <summary>[[slots.rooms]] (0.10.0): the meeting rooms. With room_list "directory", used when the directory's
    /// can't be read, filling in a capacity or floor the directory leaves blank, and adding rooms; with "listed", the
    /// only rooms offered. A room with no name here has "" (the directory's name, else its address, is used).</summary>
    public IReadOnlyList<Room> Rooms { get; init; } = [];

    /// <summary>room_list (0.13.0): "directory" (the default), the directory's rooms with [[slots.rooms]] filling
    /// blanks and adding rooms; or "listed", exactly the rooms in [[slots.rooms]], the directory only filling in a
    /// name, capacity or floor they leave blank.</summary>
    public string RoomList { get; init; } = "directory";

    /// <summary>room_floors (0.10.0): floors whose rooms come first, in this order (GJ: the third floor first).</summary>
    public IReadOnlyList<string> RoomFloors { get; init; } = [];

    /// <summary>room_prefer (0.10.0): rooms whose name or address matches come next, before the rest.</summary>
    public Regex? RoomPrefer { get; init; }

    public string Rules { get; init; } = "slots";
    public TimeSpan HoursFrom { get; init; } = TimeSpan.FromHours(9);
    public TimeSpan HoursTo { get; init; } = TimeSpan.FromHours(17);
    public TimeSpan? LunchFrom { get; init; }
    public TimeSpan? LunchTo { get; init; }
    public int StepMinutes { get; init; } = 15;
    public int MaxCandidates { get; init; } = 15;
    /// <summary>How many of each day's best candidates the "best per day" list keeps (0.9.0: default 1).</summary>
    public int PerDay { get; init; } = 1;

    /// <summary>How many clean candidates (nothing in anyone's way, not over lunch) are added under "Clean
    /// alternatives" when the best-per-day list doesn't already show them (0.9.0).</summary>
    public int CleanExtra { get; init; } = 3;
    public int PastByDays { get; init; } = 5;

    /// <summary>The organisation's domain, for the <c>external</c> test; by default the owner's own.</summary>
    public string? OrgDomain { get; init; }

    /// <summary>The starting labels (assistant/designs/meeting-slots, decision 1), used when the settings have no
    /// [[rules.slots]]: free time isn't in the way; out of office and outside attendees are fixed; a 1:1 with you
    /// and what you organised are movable; sprint ceremonies, tentative meetings, people's own blocked time and large
    /// meetings are soft; anything else is fixed.</summary>
    public static IReadOnlyList<Rule> BuiltInRules =>
    [
        new() { Where = "built-in slots (1)", ShowAs = "free", Count = "skip" },
        new() { Where = "built-in slots (2)", ShowAs = "oof", Label = "fixed", Why = "away (shown as out of office)" },
        new() { Where = "built-in slots (3)", External = true, Label = "fixed", Why = "with people outside the organisation" },
        new() { Where = "built-in slots (4)", OneToOneWith = "owner", Label = "movable", Why = "a 1:1 with you" },
        new() { Where = "built-in slots (5)", OwnerOrganizes = true, Label = "movable", Why = "you organised it" },
        new() { Where = "built-in slots (6)", Subject = new Regex(SprintCeremonies, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                Label = "soft", Why = "a sprint ceremony" },
        new() { Where = "built-in slots (7)", Response = ["tentative"], Label = "soft", Why = "they're tentative" },
        new() { Where = "built-in slots (8)", OwnBlock = true, Label = "soft", Why = "their own blocked time" },
        new() { Where = "built-in slots (9)", MinAttendees = 12, Label = "soft", Why = "a large meeting, where they're one of many" },
    ];

    /// <summary>Sprint ceremonies, by subject: stand-ups, refinement, sprint planning, sprint reviews and retros.
    /// "Planning" and "review" alone are left out: too many other meetings use them.</summary>
    public const string SprintCeremonies =
        @"\b(stand-?up|daily scrum|(backlog )?refinement|sprint planning|sprint review|retro|retrospective)\b";

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d-(([01]\d|2[0-3]):[0-5]\d|24:00)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Window();

    /// <summary>A settings value as it was written, for an error message.</summary>
    private static string Shown(object? value) => value is string text ? $"\"{text}\"" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "nothing";

    internal static SlotSettings Parse(TomlTable raw, string file)
    {
        if (!raw.TryGetValue("slots", out var s))
            return new SlotSettings();
        UsageException Bad(string message) => new($"{file}: {message}");
        if (s is not TomlTable table)
            throw Bad("[slots] should be a table.");
        foreach (var key in table.Keys)
            if (!Keys.Contains(key))
                throw Bad($"unknown setting '{key}' in [slots] (known: {string.Join(", ", Keys)}).");

        int Whole(string key, int fallback, int min, int max)
        {
            if (!table.TryGetValue(key, out var v))
                return fallback;
            return v is long l && l >= min && l <= max ? (int)l : throw Bad($"slots.{key} should be a whole number from {min} to {max}.");
        }

        (TimeSpan From, TimeSpan To)? Range(string key)
        {
            if (!table.TryGetValue(key, out var v))
                return null;
            if (v is not string text || !Window().IsMatch(text))
                throw Bad($"slots.{key} should be \"hh:mm-hh:mm\", such as \"09:00-17:00\".");
            var from = TimeSpan.ParseExact(text[..5], @"hh\:mm", CultureInfo.InvariantCulture);
            var to = text[6..] == "24:00" ? TimeSpan.FromHours(24) : TimeSpan.ParseExact(text[6..], @"hh\:mm", CultureInfo.InvariantCulture);
            return to > from ? (from, to) : throw Bad($"slots.{key} should end after it starts.");
        }

        string? Text(string key) => table.TryGetValue(key, out var v)
            ? v as string is { Length: > 0 } t ? t : throw Bad($"slots.{key} should be a non-empty string.")
            : null;

        var rooms = new List<Room>();
        if (table.TryGetValue("rooms", out var r))
        {
            if (r is not TomlTableArray list)
                throw Bad("slots.rooms should be a list of [[slots.rooms]] tables.");
            var n = 0;
            foreach (var room in list)
            {
                n++;
                foreach (var key in room.Keys)
                    if (!RoomKeys.Contains(key))
                        throw Bad($"unknown setting '{key}' in [[slots.rooms]] {n} (known: {string.Join(", ", RoomKeys)}).");
                string Required(string key) => room.TryGetValue(key, out var v) && v is string { Length: > 0 } s
                    ? s.Trim() : throw Bad($"[[slots.rooms]] {n}: {key} should be a non-empty string.");
                int? capacity = !room.TryGetValue("capacity", out var c) ? null
                    : c is long l && l is >= 1 and <= 1000 ? (int)l : throw Bad($"[[slots.rooms]] {n}: capacity should be a whole number from 1 to 1000.");
                string? floor = !room.TryGetValue("floor", out var f) ? null
                    : f is string { Length: > 0 } fs ? fs.Trim() : f is long fl ? fl.ToString(CultureInfo.InvariantCulture)
                    : throw Bad($"[[slots.rooms]] {n}: floor should be a string, such as \"3\".");
                var address = Required("address");
                if (!address.Contains('@'))
                    throw Bad($"[[slots.rooms]] {n}: address should be the room's email address.");
                var name = room.ContainsKey("name") ? Required("name") : "";
                var priority = !room.TryGetValue("priority", out var pv) ? "normal"
                    : pv is string ps && ps.Trim() is "normal" or "low" ? ps.Trim()
                    : throw Bad($"[[slots.rooms]] {n}: priority should be \"normal\" or \"low\" (got {Shown(pv)}).");
                rooms.Add(new Room(name, address, capacity, floor, LowPriority: priority == "low"));
            }
        }
        var floors = new List<string>();
        if (table.TryGetValue("room_floors", out var fv))
        {
            if (fv is not TomlArray array || array.Any(x => x is not (string { Length: > 0 } or long)))
                throw Bad("slots.room_floors should be a list of floors, such as [\"3\", \"2\"].");
            floors.AddRange(array.Select(x => x is long l ? l.ToString(CultureInfo.InvariantCulture) : ((string)x!).Trim()));
        }
        Regex? prefer = null;
        if (Text("room_prefer") is { } pattern)
        {
            try
            {
                prefer = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException error)
            {
                throw Bad($"slots.room_prefer isn't a valid regular expression: {error.Message}");
            }
        }

        var roomList = !table.TryGetValue("room_list", out var lv) ? "directory"
            : lv is string ls && ls.Trim() is "directory" or "listed" ? ls.Trim()
            : throw Bad($"slots.room_list should be \"directory\" or \"listed\" (got {Shown(lv)}).");
        if (roomList == "listed" && rooms.Count == 0)
            throw Bad("slots.room_list = \"listed\" offers only the rooms in [[slots.rooms]], and there are none.");

        var hours = Range("hours");
        var lunch = Range("lunch");
        return new SlotSettings
        {
            Rules = Text("rules") ?? "slots",
            HoursFrom = hours?.From ?? TimeSpan.FromHours(9),
            HoursTo = hours?.To ?? TimeSpan.FromHours(17),
            LunchFrom = lunch?.From,
            LunchTo = lunch?.To,
            StepMinutes = Whole("step_minutes", 15, 5, 240),
            MaxCandidates = Whole("max_candidates", 15, 1, 100),
            PerDay = Whole("per_day", 1, 1, 50),
            CleanExtra = Whole("clean_extra", 3, 0, 20),
            PastByDays = Whole("past_by_days", 5, 0, 30),
            OrgDomain = Text("org_domain"),
            Rooms = rooms,
            RoomList = roomList,
            RoomFloors = floors,
            RoomPrefer = prefer,
        };
    }
}

/// <summary>What `slots` was asked for: the people (the owner always among the essential), how long, and when.</summary>
public sealed record SlotRequest(
    IReadOnlyList<Person> Essential, IReadOnlyList<Person> Optional, int Minutes, DateTime From, DateTime By,
    DateTime Until, string Place, int MaxCandidates, string? Topic = null, bool RoomOnly = false);

/// <summary>Something in the way for one person at a candidate time: its subject (when visible), its time, how
/// easily it gives (fixed, soft or movable) and why, and which rule said so.</summary>
public sealed record SlotItem(string? Subject, DateTime Start, DateTime End, string Label, string Why, string Rule, bool DetailsVisible);

/// <summary>One person at a candidate time: what's in the way (nothing: free), or that their calendar can't be read
/// even as free/busy. TitlesOnly (0.8.0): read through free/busy, so who's invited and their responses aren't known.</summary>
public sealed record SlotPerson(Person Person, bool Essential, bool Readable, IReadOnlyList<SlotItem> Items, bool TitlesOnly = false)
{
    public bool Free => Readable && Items.Count == 0;

    /// <summary>0 free, 1 movable, 2 soft, 3 fixed.</summary>
    public int Worst => Items.Count == 0 ? 0 : Items.Max(i => Slots.Rank(i.Label));
}

/// <summary>A candidate time. LatestStart (0.8.0): adjacent starts with exactly the same things in the way are one
/// candidate, Start being the earliest of them and LatestStart the last (null when there's only one).</summary>
public sealed record SlotCandidate(DateTime Start, DateTime End, bool PastBy, string? OwnerLocation, bool Lunch,
    IReadOnlyList<SlotPerson> People, DateTime? LatestStart = null, string Section = "by-day", bool RoomSought = false,
    Room? Room = null)
{
    /// <summary>Nothing in anyone's way (everyone readable and free) and not over lunch.</summary>
    public bool Clean => !Lunch && People.All(p => p.Free);

    /// <summary>What would have to give, a line each.</summary>
    public IReadOnlyList<string> Gives =>
        [
            .. People.SelectMany(p => p.Items.Select(i =>
                $"{p.Person.Name}{(p.Essential ? "" : " (optional)")}: {i.Subject ?? "busy (no details visible)"} ({i.Label}: {i.Why})")),
            .. Lunch ? new[] { "everyone: over lunch (soft)" } : [],
            .. RoomSought && Room is null ? new[] { "room: no room free that fits" } : [],
        ];
}

/// <summary>A meeting already in someone's calendar whose subject shares the --topic's words (0.8.0): who of the
/// people asked about has it, and its organiser where known. Listed, never a candidate.</summary>
public sealed record RelatedMeeting(string Subject, DateTime Start, DateTime End, string? Organizer, IReadOnlyList<string> People);

public sealed record SlotsReport(SlotRequest Request, string TimeZone, int Considered, int RuledOut,
    IReadOnlyList<SlotCandidate> Candidates, IReadOnlyList<string> Notes, IReadOnlyList<RelatedMeeting>? Related = null,
    IReadOnlyList<string>? TitlesOnly = null, string? RoomsFrom = null);

/// <summary>The rooms `slots` chooses from (0.13.0). From: "directory" (the directory's, room_list "directory"),
/// "listed" ([[slots.rooms]] with the directory filling blanks, room_list "listed") or "settings" (the directory's
/// couldn't be read: NotRead says why). Mode: room_list. Filled: (the address in lower case, "capacity:" or "floor:"
/// and the source) for each value filled in from the other source.</summary>
public sealed record RoomListing(IReadOnlyList<Room> Rooms, string From, string Mode, string? NotRead,
    IReadOnlySet<(string Address, string What)> Filled, string? NotReadFix = null)
{
    /// <summary>Where a room's capacity or floor was filled in from ("directory" or "settings"), or null when it's
    /// the list's own.</summary>
    public string? FilledFrom(Room room, string what) =>
        Filled.Contains((room.Address.ToLowerInvariant(), what + ":directory")) ? "directory"
        : Filled.Contains((room.Address.ToLowerInvariant(), what + ":settings")) ? "settings" : null;
}

/// <summary>`slots`: candidate times for a meeting with several people, and for each person what's in the way,
/// labelled fixed, soft or movable by rules (0.7.0; assistant/designs/meeting-slots). It only reads, and only prints:
/// nothing about anyone's calendar is written to disk.</summary>
public static class Slots
{
    private static readonly CultureInfo En = CultureInfo.InvariantCulture;

    public static int Rank(string label) => label switch { "movable" => 1, "soft" => 2, "fixed" => 3, _ => 0 };

    /// <summary>The day n working days (Monday to Friday) after this one.</summary>
    public static DateTime AddWorkingDays(DateTime day, int n)
    {
        var d = day.Date;
        while (n > 0)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                n--;
        }
        return d;
    }

    /// <summary>The rule list the labels come from: [slots] rules, or the built-in list when that's "slots" and the
    /// settings have none.</summary>
    public static IReadOnlyList<Rule> RulesFor(Config config)
    {
        var name = config.Slots.Rules;
        if (config.Summary.Rules.TryGetValue(name, out var rules))
            return rules;
        if (name == "slots")
            return SlotSettings.BuiltInRules;
        throw new UsageException($"{config.Path}: slots.rules: there's no rule list '{name}' ([[rules.{name}]]).");
    }

    public static SlotsReport Build(Config config, ISource source, SlotRequest request, DateTime now)
    {
        var settings = config.Slots;
        var rules = RulesFor(config);
        var context = new RuleContext(source, config);
        var from = request.From.Date;
        var to = request.Until.Date.AddDays(1);
        var notes = new List<string>();

        var everyone = request.Essential.Select(p => (Person: p, Essential: true))
            .Concat(request.Optional.Select(p => (Person: p, Essential: false))).ToList();
        var calendars = new Dictionary<string, IReadOnlyList<Event>?>(StringComparer.OrdinalIgnoreCase);
        var titlesOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Their calendars four at a time (0.15.0), then taken in order: a refusal is noted where it was before.
        var reads = Fanout.Read(everyone, p => CalendarReads.Read(source, p.Person, from, to));
        for (var index = 0; index < everyone.Count; index++)
        {
            var person = everyone[index].Person;
            try
            {
                var read = reads[index];
                calendars[person.Address] = read.Events.Where(e => !e.Cancelled).ToList();
                if (read.FreeBusyOnly)
                {
                    titlesOnly.Add(person.Address);
                    notes.Add($"{person.Name}: titles only (free/busy), as Outlook shows their calendar; who's invited and "
                              + "their responses aren't visible, so rules about those don't apply.");
                }
            }
            catch (M365Graph.GraphRequestException error) when ((int)error.Status is 403 or 404)
            {
                calendars[person.Address] = null;
                notes.Add($"{person.Name}: neither their calendar nor their free/busy can be read: shown as not visible.");
            }
        }
        var me = request.Essential[0];
        var plan = source.WorkPlan(me, from, to);

        DayOff DayOffFor(Person person, DateTime day)
        {
            var events = calendars[person.Address] ?? [];
            var self = context.AddressOf(person);
            var onDay = events.Where(e => e.Start < day.AddDays(1) && e.End > day).Select(e =>
            {
                var organizer = e.OrganizerAddress?.ToLowerInvariant();
                var mine = (organizer is null || organizer == self) && (e.Invitees ?? []).All(a => a.Type == "resource");
                return new DayEvent(e.Subject, e.Start, e.End, e.AllDay, e.ShowAs, e.Categories, mine, e.Attendees);
            }).ToList();
            return DayOffRules.Classify(config.Leave, onDay, DateOnly.FromDateTime(day));
        }

        var considered = 0;
        var ruledOut = 0;
        var kept = new List<SlotCandidate>();
        var skippedDays = new List<string>();
        for (var day = from; day < to; day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            var mine = DayOffFor(me, day);
            if (mine.Kind is DayOffKind.Leave or DayOffKind.BankHoliday)
            {
                skippedDays.Add($"{day:ddd d MMM} ({(mine.Kind == DayOffKind.BankHoliday ? "bank holiday" : "your leave")})");
                continue;
            }
            var earliest = day + settings.HoursFrom;
            var latest = day + settings.HoursTo;
            var midday = day + DayOffRules.Midday.ToTimeSpan();
            if (mine.Kind == DayOffKind.HalfDay && mine.Half == HalfOfDay.Am)
                earliest = earliest < midday ? midday : earliest;
            if (mine.Kind == DayOffKind.HalfDay && mine.Half == HalfOfDay.Pm)
                latest = latest > midday ? midday : latest;
            var dayOffs = everyone.ToDictionary(p => p.Person.Address, p => p.Person == me ? mine : DayOffFor(p.Person, day),
                StringComparer.OrdinalIgnoreCase);

            for (var start = earliest; start.AddMinutes(request.Minutes) <= latest; start = start.AddMinutes(settings.StepMinutes))
            {
                if (start <= now)
                    continue;
                var end = start.AddMinutes(request.Minutes);
                considered++;
                var people = everyone.Select(p => Person(p.Person, p.Essential, start, end, dayOffs[p.Person.Address],
                    calendars[p.Person.Address], rules, context, p.Person == me ? plan : null)
                    with { TitlesOnly = titlesOnly.Contains(p.Person.Address) }).ToList();
                if (people.Any(p => p.Essential && p.Worst == 3))
                {
                    ruledOut++;
                    continue;
                }
                var lunch = settings.LunchFrom is { } lf && settings.LunchTo is { } lt && start < day + lt && end > day + lf;
                var location = plan?.FirstOrDefault(s => s.Start <= start && s.End > start)?.Location;
                kept.Add(new SlotCandidate(start, end, day > request.By.Date, location, lunch, people));
            }
        }
        if (skippedDays.Count > 0)
            notes.Insert(0, $"No candidates on {string.Join(", ", skippedDays)}.");

        var inPerson = request.Place == "in-person";
        string? roomsFrom = null;
        if (request.Place is "in-person" or "either" && kept.Any(c => c.OwnerLocation == "office"))
            (kept, roomsFrom) = WithRooms(kept, config, source, everyone.Count, from, to, notes);
        var sorted = Collapse(kept, settings.StepMinutes)
            .OrderBy(c => Math.Max(c.People.Where(p => p.Essential).Select(p => p.Worst).DefaultIfEmpty(0).Max(), c.Lunch ? 2 : 0))
            .ThenBy(c => c.People.Count(p => p.Essential && p.Items.Count > 0))
            .ThenBy(c => c.PastBy)
            .ThenBy(c => c.People.Count(p => !p.Essential && p.Worst == 3))
            .ThenBy(c => c.People.Sum(p => p.Items.Count(i => i.Label == "soft")))
            .ThenBy(c => inPerson && c.OwnerLocation == "office" && c.Room is null)
            .ThenBy(c => inPerson && c.OwnerLocation != "office")
            .ThenBy(c => c.Start)
            .ToList();
        if (request.RoomOnly)
        {
            var before = sorted.Count;
            sorted = [.. sorted.Where(c => c.Room is not null)];
            if (before > sorted.Count)
                notes.Add($"--room-only: {before - sorted.Count} time{(before - sorted.Count == 1 ? "" : "s")} left out with no room "
                          + "(a remote day, or no room free that fits).");
        }
        var chosen = Choose(sorted, settings, request.MaxCandidates);
        var related = request.Topic is { } topic ? Related(topic, everyone.Select(p => p.Person), calendars) : null;
        return new SlotsReport(request, config.TimeZone.Id, considered, ruledOut, chosen, notes, related,
            [.. everyone.Where(p => titlesOnly.Contains(p.Person.Address)).Select(p => p.Person.Name)], roomsFrom);
    }

    /// <summary>The rooms to choose from, and where they came from (<see cref="RoomListing"/>). With room_list
    /// "directory" (0.10.0): the directory's (Graph /places), a capacity or floor it leaves blank filled in from
    /// [[slots.rooms]], and any room only the settings name added. With "listed" (0.13.0): exactly [[slots.rooms]],
    /// a name, capacity or floor they leave blank filled in from the directory; a directory room not listed is never
    /// offered. Either way, when the directory's can't be read, the settings' alone. A room's priority is the
    /// settings'.</summary>
    internal static RoomListing RoomList(Config config, ISource source)
    {
        var settings = config.Slots;
        var listed = settings.Rooms;
        var read = source.Rooms();
        var filled = new HashSet<(string, string)>();
        static Room Named(Room r) => r.Name.Length > 0 ? r : r with { Name = r.Address };
        if (read.Rooms is not { } directory)
            return new RoomListing([.. listed.Select(Named)], "settings", settings.RoomList, read.Why ?? $"{config.RoomsScope} not granted", filled, read.Fix);

        Room Fill(Room into, Room from, string origin)
        {
            if (into.Capacity is null && from.Capacity is not null)
                filled.Add((into.Address.ToLowerInvariant(), "capacity:" + origin));
            if (into.Floor is null && from.Floor is not null)
                filled.Add((into.Address.ToLowerInvariant(), "floor:" + origin));
            return into with
            {
                Name = into.Name.Length > 0 ? into.Name : from.Name,
                Capacity = into.Capacity ?? from.Capacity,
                Floor = into.Floor ?? from.Floor,
                Building = into.Building ?? from.Building,
            };
        }

        var directoryRooms = directory.GroupBy(r => r.Address, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        if (settings.RoomList == "listed")
            return new RoomListing([.. listed.Select(s => Named(directoryRooms.TryGetValue(s.Address, out var d) ? Fill(s, d, "directory") : s))],
                "listed", "listed", null, filled);

        var byAddress = listed.GroupBy(r => r.Address, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var merged = directory.Select(r => byAddress.TryGetValue(r.Address, out var s)
            ? Fill(r, s, "settings") with { LowPriority = s.LowPriority } : r).ToList();
        merged.AddRange(listed.Where(s => !directoryRooms.ContainsKey(s.Address)).Select(Named));
        return new RoomListing(merged, "directory", "directory", null, filled);
    }

    /// <summary>The order rooms are offered in: rooms of normal priority before low ones (0.13.0), whatever the floor;
    /// then room_floors (in their order), then rooms matching room_prefer, then the smallest that fits (a room of
    /// unknown size last), then by name.</summary>
    internal static List<Room> RankRooms(IEnumerable<Room> rooms, SlotSettings settings) =>
        [.. rooms
            .OrderBy(r => r.LowPriority ? 1 : 0)
            .ThenBy(r => r.Floor is { } f && settings.RoomFloors.Contains(f, StringComparer.OrdinalIgnoreCase)
                ? settings.RoomFloors.ToList().FindIndex(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase))
                : settings.RoomFloors.Count)
            .ThenBy(r => settings.RoomPrefer is { } p && (p.IsMatch(r.Name) || p.IsMatch(r.Address)) ? 0 : 1)
            .ThenBy(r => r.Capacity ?? int.MaxValue)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>A room for each candidate on one of the owner's office days (0.10.0; GJ: a room only when he's in the
    /// office): the first in <see cref="RankRooms"/> order that seats everyone (a blank capacity counts as fitting) and
    /// is free for the whole meeting; none is a catch. Done before adjacent starts are collapsed, so a run of starts
    /// shares its room. Remote days get no room.</summary>
    private static (List<SlotCandidate>, string?) WithRooms(List<SlotCandidate> candidates, Config config, ISource source,
        int size, DateTime from, DateTime to, List<string> notes)
    {
        var listing = RoomList(config, source);
        var rooms = listing.Rooms;
        if (rooms.Count == 0)
        {
            notes.Add(listing.From == "settings"
                ? $"No meeting rooms known: the directory's can't be read ({listing.NotRead}) and the settings list none ([[slots.rooms]])."
                : "No meeting rooms known: the directory lists none and the settings list none ([[slots.rooms]]).");
            return (candidates, listing.From);
        }
        if (listing.From == "settings")
            notes.Add($"Room sizes from settings ({listing.NotRead}).");
        var fitting = RankRooms(rooms.Where(r => r.Capacity is null || r.Capacity >= size), config.Slots);
        if (fitting.Count == 0)
            notes.Add($"No room known seats {size}.");
        var bookings = fitting.Count == 0
            ? new Dictionary<string, IReadOnlyList<(DateTime Start, DateTime End)>?>()
            : source.RoomBookings([.. fitting.Select(r => r.Address)], from, to);
        var unreadable = fitting.Where(r => bookings.GetValueOrDefault(r.Address) is null).Select(r => r.Name).ToList();
        if (unreadable.Count > 0)
            notes.Add($"Rooms whose bookings can't be read, so not offered: {string.Join(", ", unreadable)}.");

        bool Free(Room room, DateTime start, DateTime end) =>
            bookings.GetValueOrDefault(room.Address) is { } booked && !booked.Any(b => b.Start < end && b.End > start);

        var result = candidates.Select(c => c.OwnerLocation != "office" ? c
            : c with { RoomSought = true, Room = fitting.FirstOrDefault(r => Free(r, c.Start, c.End)) }).ToList();
        return (result, listing.From);
    }

    /// <summary>What's shown (0.9.0): the best of each day, sooner days first (inside the by date, then past it), so a
    /// fair trade-off this week isn't squeezed out by cleaner times next week; then, under "Clean alternatives", up to
    /// clean_extra of the clean candidates (nothing in anyone's way) the days list doesn't already show, sooner first.
    /// max_candidates caps the whole list, leaving room for the clean ones. <paramref name="sorted"/> is in quality
    /// order (movable before soft, fewer people affected, and so on), which also orders each day's own picks.</summary>
    internal static List<SlotCandidate> Choose(IReadOnlyList<SlotCandidate> sorted, SlotSettings settings, int maxCandidates)
    {
        var byDay = sorted
            .GroupBy(c => c.Start.Date)
            .OrderBy(g => g.First().PastBy)
            .ThenBy(g => g.Key)
            .SelectMany(g => g.Take(settings.PerDay))
            .ToList();
        var cleanPool = sorted.Where(c => c.Clean).OrderBy(c => c.PastBy).ThenBy(c => c.Start).ToList();
        // Room for the clean ones is reserved against what the cap leaves of the days list: a clean time is only
        // "already shown" if it survives the cut.
        var reserve = 0;
        List<SlotCandidate> days;
        while (true)
        {
            days = byDay.Take(Math.Max(1, maxCandidates - reserve)).ToList();
            var want = Math.Min(settings.CleanExtra, cleanPool.Count(c => !days.Contains(c)));
            if (want <= reserve)
                break;
            reserve = want;
        }
        var room = Math.Max(0, maxCandidates - days.Count);
        var clean = cleanPool.Where(c => !days.Contains(c)).Take(Math.Min(settings.CleanExtra, room))
            .Select(c => c with { Section = "clean" });
        return [.. days, .. clean];
    }

    /// <summary>Adjacent starts on a day (a step apart) with exactly the same things in the way, the same lunch and
    /// by-date marks, become one candidate from the first start to the last (LatestStart): a 15-minute grid otherwise
    /// fills the list with near-copies.</summary>
    internal static List<SlotCandidate> Collapse(IReadOnlyList<SlotCandidate> candidates, int stepMinutes)
    {
        static string Key(SlotCandidate c) => string.Join("|",
            [c.Lunch.ToString(), c.PastBy.ToString(), c.OwnerLocation ?? "", c.RoomSought.ToString(), c.Room?.Address ?? "",
             .. c.People.Select(p => p.Person.Address + ":" + p.Readable + ":" + string.Join(",",
                 p.Items.Select(i => $"{i.Subject}@{i.Start:yyyyMMddHHmm}-{i.End:yyyyMMddHHmm}={i.Label}")))]);
        var result = new List<SlotCandidate>();
        SlotCandidate? run = null;
        string? runKey = null;
        DateTime last = default;
        foreach (var c in candidates.OrderBy(c => c.Start))
        {
            var key = Key(c);
            if (run is not null && key == runKey && c.Start.Date == run.Start.Date && c.Start == last.AddMinutes(stepMinutes))
            {
                last = c.Start;
                run = run with { LatestStart = last };
                continue;
            }
            if (run is not null)
                result.Add(run);
            run = c;
            runKey = key;
            last = c.Start;
        }
        if (run is not null)
            result.Add(run);
        return result;
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "the", "of", "in", "on", "for", "to", "with", "about", "at", "by", "from", "into", "re", "its", "it",
        "is", "be", "our", "we", "discuss", "discussion", "meeting", "catch", "up", "call", "chat", "sync", "review",
    };

    /// <summary>The topic's significant words, lower case: stopwords dropped, except a word written in capitals
    /// ("ITS"), which is kept as an acronym.</summary>
    internal static List<string> TopicWords(string topic) =>
        System.Text.RegularExpressions.Regex.Split(topic, @"[^\p{L}\p{N}]+")
            .Where(w => w.Length > 0 && (w.Length > 1 && w.All(c => !char.IsLetter(c) || char.IsUpper(c)) || !StopWords.Contains(w)))
            .Select(w => w.ToLowerInvariant()).Distinct().ToList();

    /// <summary>Whether a subject shares at least half of the topic's significant words (at least one). A short word
    /// (four letters or fewer) must be a word of the subject; a longer one may also run across the subject's words
    /// ("FibreHub" matches "Fibre Hub").</summary>
    internal static bool SharesTopic(string subject, IReadOnlyList<string> words)
    {
        if (words.Count == 0 || string.IsNullOrWhiteSpace(subject))
            return false;
        var tokens = System.Text.RegularExpressions.Regex.Split(subject.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length > 0).ToList();
        var joined = string.Concat(tokens);
        var hits = words.Count(w => tokens.Contains(w) || (w.Length > 4 && joined.Contains(w, StringComparison.Ordinal)));
        return hits >= Math.Max(1, (words.Count + 1) / 2);
    }

    internal static List<RelatedMeeting> Related(string topic, IEnumerable<Person> people,
        IReadOnlyDictionary<string, IReadOnlyList<Event>?> calendars)
    {
        var words = TopicWords(topic);
        var found = new Dictionary<(string, DateTime, DateTime), (string? Organizer, List<string> People)>();
        foreach (var person in people)
        {
            foreach (var e in calendars.GetValueOrDefault(person.Address) ?? [])
            {
                if (!SharesTopic(e.Subject, words))
                    continue;
                var key = (e.Subject, e.Start, e.End);
                if (!found.TryGetValue(key, out var entry))
                    found[key] = entry = (e.Organizer, []);
                else if (entry.Organizer is null && e.Organizer is not null)
                    found[key] = entry = (e.Organizer, entry.People);
                entry.People.Add(person.Name);
            }
        }
        return [.. found.OrderBy(f => f.Key.Item2).Select(f => new RelatedMeeting(f.Key.Item1, f.Key.Item2, f.Key.Item3, f.Value.Organizer, f.Value.People))];
    }

    private static SlotPerson Person(Person person, bool essential, DateTime start, DateTime end, DayOff dayOff,
        IReadOnlyList<Event>? events, IReadOnlyList<Rule> rules, RuleContext context, IReadOnlyList<WorkSegment>? plan)
    {
        if (events is null)
            return new SlotPerson(person, essential, false, []);
        var items = new List<SlotItem>();
        var midday = start.Date + DayOffRules.Midday.ToTimeSpan();
        switch (dayOff.Kind)
        {
            case DayOffKind.Leave or DayOffKind.BankHoliday:
                return new SlotPerson(person, essential, true,
                [
                    new SlotItem(dayOff.Entry?.Subject, start.Date, start.Date.AddDays(1), "fixed",
                        dayOff.Kind == DayOffKind.BankHoliday ? "a bank holiday" : "on leave", "leave", dayOff.Entry is not null),
                ]);
            case DayOffKind.HalfDay when dayOff.Half == HalfOfDay.Unknown:
                items.Add(new SlotItem(dayOff.Entry?.Subject, start.Date, start.Date.AddDays(1), "soft",
                    "half a day's leave, which half isn't known", "leave", dayOff.Entry is not null));
                break;
            case DayOffKind.HalfDay when (dayOff.Half == HalfOfDay.Am && start < midday) || (dayOff.Half == HalfOfDay.Pm && end > midday):
                items.Add(new SlotItem(dayOff.Entry?.Subject, start.Date, start.Date.AddDays(1), "fixed",
                    $"half a day's leave ({(dayOff.Half == HalfOfDay.Am ? "morning" : "afternoon")})", "leave", dayOff.Entry is not null));
                break;
        }
        if (plan?.FirstOrDefault(s => s.Location == "timeOff" && s.Start < end && s.End > start) is { } off)
            items.Add(new SlotItem("Time off (work plan)", off.Start, off.End, "fixed", "time off in your work plan", "work plan", true));

        foreach (var e in events.Where(e => e.Start < end && e.End > start))
        {
            if (RuleContext.ResponseOf(e) == "declined")
                continue;
            if (string.IsNullOrWhiteSpace(e.Subject))
            {
                if (e.ShowAs.Equals("free", StringComparison.OrdinalIgnoreCase))
                    continue;
                var soft = e.ShowAs.Equals("tentative", StringComparison.OrdinalIgnoreCase);
                items.Add(new SlotItem(null, e.Start, e.End, soft ? "soft" : "fixed",
                    soft ? "shown as tentative; no details visible" : "busy; no details visible", "no details", false));
                continue;
            }
            var (_, rule) = context.Classify(e, rules, person);
            if (rule is null && e.FreeBusy)   // titles only: no organiser or response to judge by, so its show-as
            {
                var soft = e.ShowAs.Equals("tentative", StringComparison.OrdinalIgnoreCase);
                items.Add(new SlotItem(e.Subject, e.Start, e.End, soft ? "soft" : "fixed",
                    soft ? "shown as tentative (titles only)" : "someone else's meeting (titles only)", "free/busy", true));
            }
            else if (rule is null)
                items.Add(new SlotItem(e.Subject, e.Start, e.End, "fixed", "someone else's meeting (no rule matched)", "none", true));
            else if (rule.Label is { } label)
                items.Add(new SlotItem(e.Subject, e.Start, e.End, label, rule.Why ?? label, rule.Where, true));
            else if (rule.Count == "not-working")
                items.Add(new SlotItem(e.Subject, e.Start, e.End, "soft", "not working time (lunch, travel)", rule.Where, true));
            else if (rule.Count == "leave")
                items.Add(new SlotItem(e.Subject, e.Start, e.End, "fixed", "leave", rule.Where, true));
            else if (rule.Count is null)   // a summary rule (a group) from a borrowed list: no label, so as unmatched
                items.Add(new SlotItem(e.Subject, e.Start, e.End, "fixed", "someone else's meeting (no label for it)", rule.Where, true));
            // count = "skip": not in the way (free time)
        }
        return new SlotPerson(person, essential, true, items);
    }

    private static string Time(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm", En);

    public static string Json(SlotsReport report)
    {
        var r = report.Request;
        var root = new JsonObject
        {
            ["minutes"] = r.Minutes,
            ["from"] = r.From.ToString("yyyy-MM-dd", En),
            ["by"] = r.By.ToString("yyyy-MM-dd", En),
            ["until"] = r.Until.ToString("yyyy-MM-dd", En),
            ["place"] = r.Place,
            ["timeZone"] = report.TimeZone,
            ["people"] = new JsonArray([
                .. r.Essential.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["address"] = p.Address, ["essential"] = true }),
                .. r.Optional.Select(p => (JsonNode)new JsonObject { ["name"] = p.Name, ["address"] = p.Address, ["essential"] = false }),
            ]),
            ["considered"] = report.Considered,
            ["ruledOut"] = report.RuledOut,
            ["notes"] = new JsonArray([.. report.Notes.Select(n => (JsonNode)JsonValue.Create(n))]),
            ["titlesOnly"] = new JsonArray([.. (report.TitlesOnly ?? []).Select(n => (JsonNode)JsonValue.Create(n))]),
            ["roomsFrom"] = report.RoomsFrom,
            ["roomOnly"] = r.RoomOnly,
            ["topic"] = r.Topic,
            ["related"] = report.Related is null ? null : new JsonArray([.. report.Related.Select(m => (JsonNode)new JsonObject
            {
                ["subject"] = m.Subject,
                ["start"] = Time(m.Start),
                ["end"] = Time(m.End),
                ["organizer"] = m.Organizer,
                ["people"] = new JsonArray([.. m.People.Select(p => (JsonNode)JsonValue.Create(p))]),
            })]),
            ["candidates"] = new JsonArray([.. report.Candidates.Select(c => (JsonNode)new JsonObject
            {
                ["section"] = c.Section,
                ["start"] = Time(c.Start),
                ["end"] = Time(c.End),
                ["latestStart"] = c.LatestStart is { } latest ? Time(latest) : null,
                ["pastBy"] = c.PastBy,
                ["ownerLocation"] = c.OwnerLocation,
                ["roomSought"] = c.RoomSought,
                ["room"] = c.Room is { } room ? new JsonObject
                {
                    ["name"] = room.Name,
                    ["address"] = room.Address,
                    ["capacity"] = room.Capacity,
                    ["floor"] = room.Floor,
                } : null,
                ["lunch"] = c.Lunch,
                ["people"] = new JsonArray([.. c.People.Select(p => (JsonNode)new JsonObject
                {
                    ["name"] = p.Person.Name,
                    ["address"] = p.Person.Address,
                    ["essential"] = p.Essential,
                    ["readable"] = p.Readable,
                    ["titlesOnly"] = p.TitlesOnly,
                    ["free"] = p.Free,
                    ["items"] = new JsonArray([.. p.Items.Select(i => (JsonNode)new JsonObject
                    {
                        ["subject"] = i.Subject,
                        ["start"] = Time(i.Start),
                        ["end"] = Time(i.End),
                        ["label"] = i.Label,
                        ["why"] = i.Why,
                        ["rule"] = i.Rule,
                        ["detailsVisible"] = i.DetailsVisible,
                    })]),
                })]),
                ["gives"] = new JsonArray([.. c.Gives.Select(g => (JsonNode)JsonValue.Create(g))]),
            })]),
        };
        return PyCompat.PyJson.Dump(root, 2, false) + "\n";
    }

    public static string Table(SlotsReport report)
    {
        var r = report.Request;
        var b = new StringBuilder();
        string Names(IEnumerable<Person> people) => string.Join(", ", people.Select(p => p.Name));
        b.Append(En, $"Slots for {r.Minutes} minutes with {Names(r.Essential)}");
        if (r.Optional.Count > 0)
            b.Append(En, $" (optional: {Names(r.Optional)})");
        b.Append(En, $", {r.From:ddd d MMM} to {r.Until:ddd d MMM} (by {r.By:ddd d MMM}; {r.Place}).\n");
        b.Append(En, $"{report.Considered} times looked at; {report.RuledOut} ruled out by a fixed meeting for someone essential; ");
        b.Append(En, $"{report.Candidates.Count} shown.\n");
        foreach (var note in report.Notes)
            b.Append(note).Append('\n');
        var n = 0;
        string? section = null;
        foreach (var c in report.Candidates)
        {
            if (c.Section != section)
            {
                b.Append('\n').Append(c.Section == "clean"
                    ? "Clean alternatives (nothing in anyone's way):"
                    : "Best per day, sooner days first:").Append('\n');
                section = c.Section;
            }
            b.Append('\n').Append(En, $"{++n}. {c.Start:ddd d MMM HH:mm}-{c.End:HH:mm}");
            if (c.LatestStart is { } latestStart)
                b.Append(En, $" (or start up to {latestStart:HH:mm})");
            if (c.OwnerLocation is { } where)
                b.Append(En, $"  you: {where}");
            if (c.PastBy)
                b.Append("  (past the by date)");
            if (c.Lunch)
                b.Append("  (over lunch)");
            if (c.Room is { } room)
                b.Append(En, $"  room: {room.Name}{(room.Capacity is { } seats ? $" ({seats})" : "")}");
            else if (c.RoomSought)
                b.Append("  room: no room free that fits");
            b.Append('\n');
            foreach (var p in c.People)
            {
                b.Append(En, $"   {p.Person.Name}{(p.Essential ? "" : " (optional)")}{(p.TitlesOnly ? " [titles only]" : "")}: ");
                if (!p.Readable)
                    b.Append("not visible (neither calendar nor free/busy)\n");
                else if (p.Items.Count == 0)
                    b.Append("free\n");
                else
                    b.Append(string.Join("; ", p.Items.Select(i =>
                        $"{i.Label}: {i.Subject ?? "busy"} {i.Start:HH:mm}-{i.End:HH:mm} ({i.Why})"))).Append('\n');
            }
        }
        if (report.Candidates.Count == 0)
            b.Append("\nNo time works without moving a fixed meeting for someone essential: try a later --until, or make someone optional.\n");
        if (report.Related is { } related)
        {
            b.Append(En, $"\nRelated meetings (\"{r.Topic}\"): ");
            if (related.Count == 0)
                b.Append("none found.\n");
            else
            {
                b.Append('\n');
                foreach (var m in related)
                    b.Append(En, $"  {m.Start:ddd d MMM HH:mm}-{m.End:HH:mm}  {m.Subject}")
                        .Append(m.Organizer is { } org ? $"  (organiser {org})" : "")
                        .Append(En, $"  in: {string.Join(", ", m.People)}\n");
            }
        }
        return b.ToString();
    }
}
