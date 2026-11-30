using System.Net;
using M365Graph;

namespace CalendarReport.Tests;

/// <summary>0.13.0: [slots] room_list ("directory" or "listed"), a room's priority ("normal" or "low"), and why the
/// directory's rooms couldn't be read (the permission not granted, or Graph refusing /places). The owner is in the
/// office on Mon 23 Nov.</summary>
public sealed class RoomListTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "calendar-report-roomlist-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSource source = new();
    private static readonly DateTime Today = new(2026, 11, 22);   // a Sunday
    private static readonly DateTime Now = new(2026, 11, 22, 18, 0, 0);

    private const string Ann = "ann@example.com";
    private const string R2 = "room2.a@example.com";
    private const string R3Small = "room3.a@example.com";
    private const string R3Big = "room3.b@example.com";
    private const string Charger = "charger@example.com";   // a "room" in the directory that isn't a meeting room

    private const string Hourly = "[slots]\nper_day = 50\nstep_minutes = 60\nmax_candidates = 100\n";

    private const string Refused = "Graph refused /places with 403 ErrorAccessDenied: Access is denied";

    public RoomListTests()
    {
        Directory.CreateDirectory(dir);
        source.Calendars["me"] = [];
        source.Calendars[Ann] = [];
        source.MyPlan.Add(new WorkSegment(DateTime.Parse("2026-11-23T09:00"), DateTime.Parse("2026-11-23T17:00"), "office"));
        foreach (var room in new[] { R2, R3Small, R3Big, Charger })
            source.Bookings[room] = [];
        source.DirectoryRooms =
        [
            new Room("Directory 3.A", R3Small, 4, "3", "HQ"),
            new Room("Directory 3.B", R3Big, 10, "3", "HQ"),
            new Room("EV charger 1", Charger, null, "3"),
        ];
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string text)
    {
        var path = Path.Combine(dir, "config.toml");
        File.WriteAllText(path, "time_zone = \"GMT Standard Time\"\n" + text);
        return path;
    }

    private Config Settings(string text) => Config.Load(Write(text), _ => null);

    private SlotsReport Build(Config config)
    {
        var request = new SlotRequest([source.Resolve("me"), source.Resolve(Ann)], [], 30,
            DateTime.Parse("2026-11-23"), DateTime.Parse("2026-11-23"), DateTime.Parse("2026-11-23"), "in-person", 100);
        return Slots.Build(config, source, request, Now);
    }

    private static SlotCandidate At(SlotsReport report, string start) =>
        report.Candidates.Single(c => c.Start == DateTime.Parse(start));

    private void Busy(string room, string start, string end) =>
        source.Bookings[room].Add((DateTime.Parse(start), DateTime.Parse(end)));

    private (int Code, string Out, string Err) Run(string config, params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var errors = new StringWriter { NewLine = "\n" };
        var code = Cli.Run(["--config", Write(config), .. args], new CliHost
        {
            Out = output, Err = errors, Source = _ => source, Today = () => Today, Now = _ => Now, Env = _ => null,
        });
        return (code, output.ToString(), errors.ToString());
    }

    /// <summary>Two listed rooms: one the directory has (no name, size or floor given: the directory's are taken), one
    /// it doesn't; and a third the directory has, whose capacity the settings give (theirs wins).</summary>
    private const string Listed =
        "room_list = \"listed\"\n" +
        "[[slots.rooms]]\naddress = \"ROOM3.B@example.com\"\n" +
        "[[slots.rooms]]\nname = \"Room 2.A\"\naddress = \"room2.a@example.com\"\ncapacity = 4\nfloor = \"2\"\n" +
        "[[slots.rooms]]\nname = \"Room 3.A\"\naddress = \"room3.a@example.com\"\ncapacity = 6\n";

    [Fact]
    public void Listed_offers_only_the_listed_rooms_with_the_directorys_sizes_for_the_blanks()
    {
        var listing = Slots.RoomList(Settings(Hourly + Listed), source);
        Assert.Equal("listed", listing.From);
        Assert.Equal("listed", listing.Mode);
        Assert.Null(listing.NotRead);
        Assert.Equal(["ROOM3.B@example.com", R2, R3Small], listing.Rooms.Select(r => r.Address));
        var big = listing.Rooms[0];
        Assert.Equal("Directory 3.B", big.Name);   // matched by address, whatever its case
        Assert.Equal(10, big.Capacity);
        Assert.Equal("3", big.Floor);
        Assert.Equal("HQ", big.Building);
        Assert.Equal("directory", listing.FilledFrom(big, "capacity"));
        var small = listing.Rooms[2];
        Assert.Equal("Room 3.A", small.Name);
        Assert.Equal(6, small.Capacity);   // the settings' own
        Assert.Null(listing.FilledFrom(small, "capacity"));
        Assert.Equal("3", small.Floor);   // left blank: the directory's
        Assert.Equal("directory", listing.FilledFrom(small, "floor"));
        Assert.DoesNotContain(listing.Rooms, r => r.Address == Charger);
    }

    [Fact]
    public void Listed_never_offers_a_directory_room_that_isnt_listed()
    {
        // Both real floor 3 rooms booked: with the directory's list the charger (no capacity, so "fitting") is offered.
        Busy(R3Small, "2026-11-23T09:00", "2026-11-23T10:00");
        Busy(R3Big, "2026-11-23T09:00", "2026-11-23T10:00");
        var directory = Build(Settings(Hourly + "room_floors = [\"3\", \"2\"]\n"));
        Assert.Equal("directory", directory.RoomsFrom);
        Assert.Equal("EV charger 1", At(directory, "2026-11-23T09:00").Room?.Name);

        var listed = Build(Settings(Hourly + "room_floors = [\"3\", \"2\"]\n" + Listed));
        Assert.Equal("listed", listed.RoomsFrom);
        Assert.Equal("Room 2.A", At(listed, "2026-11-23T09:00").Room?.Name);
        Assert.Equal("Room 3.A", At(listed, "2026-11-23T10:00").Room?.Name);
        Assert.DoesNotContain(listed.Candidates, c => c.Room?.Address == Charger);
        Assert.DoesNotContain(listed.Notes, n => n.StartsWith("Room sizes from settings", StringComparison.Ordinal));
    }

    [Fact]
    public void Listed_without_the_directory_is_the_settings_list_as_before()
    {
        source.DirectoryRooms = null;
        var config = Settings(Hourly + Listed);
        var listing = Slots.RoomList(config, source);
        Assert.Equal("settings", listing.From);
        Assert.Equal("listed", listing.Mode);
        Assert.Equal("Place.Read.All not granted", listing.NotRead);
        Assert.Equal("ROOM3.B@example.com", listing.Rooms[0].Name);   // no name and no directory: the address
        Assert.Null(listing.Rooms[0].Capacity);
        Assert.Single(Build(config).Notes, n => n == "Room sizes from settings (Place.Read.All not granted).");
    }

    [Fact]
    public void The_rooms_command_says_which_list_and_marks_what_the_directory_filled_in()
    {
        var (code, output, error) = Run(Hourly + "room_floors = [\"3\", \"2\"]\n" + Listed, "rooms");
        Assert.True(code == 0, error);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("room_list = \"listed\": only the rooms in [[slots.rooms]]; the directory fills in blanks.", lines[0]);
        Assert.Equal("3 rooms from the settings, blanks filled from the directory (Place.Read.All granted), in the order slots tries them:", lines[1]);
        Assert.Equal("  Room 3.A <room3.a@example.com>  seats 6  floor 3 (directory)  HQ", lines[2]);
        Assert.Equal("  Directory 3.B <ROOM3.B@example.com>  seats 10 (directory)  floor 3 (directory)  HQ", lines[3]);
        Assert.Equal("  Room 2.A <room2.a@example.com>  seats 4  floor 2", lines[4]);
        Assert.Equal(5, lines.Length);
    }

    private const string Priorities =
        "[[slots.rooms]]\nname = \"Room 2.A\"\naddress = \"room2.a@example.com\"\ncapacity = 4\nfloor = \"2\"\npriority = \"low\"\n" +
        "[[slots.rooms]]\nname = \"Room 3.A\"\naddress = \"room3.a@example.com\"\ncapacity = 4\nfloor = \"3\"\npriority = \"low\"\n" +
        "[[slots.rooms]]\nname = \"Room 3.B\"\naddress = \"room3.b@example.com\"\ncapacity = 10\nfloor = \"3\"\npriority = \"normal\"\n";

    [Fact]
    public void A_low_priority_room_comes_after_every_normal_room_that_fits_whatever_the_floor()
    {
        source.DirectoryRooms = null;
        // Floor 2 first: the low rooms would lead on floor and size, but the normal one comes first.
        var config = Settings(Hourly + "room_floors = [\"2\", \"3\"]\n" + Priorities);
        Assert.Equal(["Room 3.B", "Room 2.A", "Room 3.A"],
            Slots.RankRooms(Slots.RoomList(config, source).Rooms, config.Slots).Select(r => r.Name));   // the low ones by floor
        Assert.Equal("Room 3.B", At(Build(config), "2026-11-23T09:00").Room?.Name);
        Busy(R3Big, "2026-11-23T09:00", "2026-11-23T10:00");
        Assert.Equal("Room 2.A", At(Build(config), "2026-11-23T09:00").Room?.Name);   // a low room when no normal one is free
        Assert.Equal("Room 3.B", At(Build(config), "2026-11-23T10:00").Room?.Name);

        // Among the low rooms, the same order: floor 3 first now.
        var floor3 = Settings(Hourly + "room_floors = [\"3\", \"2\"]\n" + Priorities);
        Assert.Equal(["Room 3.B", "Room 3.A", "Room 2.A"],
            Slots.RankRooms(Slots.RoomList(floor3, source).Rooms, floor3.Slots).Select(r => r.Name));
    }

    [Fact]
    public void A_low_priority_room_doesnt_count_when_it_doesnt_fit()
    {
        source.DirectoryRooms = null;
        var config = Settings(Hourly +
            "[[slots.rooms]]\nname = \"Big\"\naddress = \"room3.b@example.com\"\ncapacity = 10\npriority = \"low\"\n" +
            "[[slots.rooms]]\nname = \"Pod\"\naddress = \"room3.a@example.com\"\ncapacity = 1\n");
        Assert.Equal("Big", At(Build(config), "2026-11-23T09:00").Room?.Name);   // the pod seats one: only the low room fits
    }

    [Fact]
    public void Priority_applies_to_a_directory_room_by_address_and_rooms_lists_the_low_ones_last_marked()
    {
        var settings = Hourly + "room_floors = [\"3\"]\n" +
            "[[slots.rooms]]\naddress = \"charger@example.com\"\npriority = \"low\"\n" +
            "[[slots.rooms]]\naddress = \"room3.a@example.com\"\npriority = \"low\"\n";
        var (code, output, error) = Run(settings, "rooms");
        Assert.True(code == 0, error);
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("room_list = \"directory\": the directory's rooms; [[slots.rooms]] fills in blanks and adds rooms.", lines[0]);
        Assert.Equal("3 rooms from the directory (Place.Read.All granted), in the order slots tries them:", lines[1]);
        Assert.Equal("  Directory 3.B <room3.b@example.com>  seats 10  floor 3  HQ", lines[2]);
        Assert.Equal("  Directory 3.A <room3.a@example.com>  seats 4  floor 3  HQ  low priority", lines[3]);
        Assert.Equal("  EV charger 1 <charger@example.com>  seats ?  floor 3  low priority", lines[4]);
    }

    [Fact]
    public void The_directory_mode_marks_what_the_settings_filled_in()
    {
        var (code, output, error) = Run(Hourly + "[[slots.rooms]]\naddress = \"charger@example.com\"\ncapacity = 1\n", "rooms");
        Assert.True(code == 0, error);
        Assert.Contains("  EV charger 1 <charger@example.com>  seats 1 (settings)  floor 3\n", output, StringComparison.Ordinal);
    }

    // --- Why the directory's rooms couldn't be read ---

    private Config Plain() => Settings("");

    /// <summary>A sign-in whose every silent request is refused as Microsoft refuses an unconsented scope; rules, when
    /// given, say which permissions need an admin.</summary>
    private GraphSource Refusing(FakeHttp http, ConsentRules? rules = null, SignInNeededException? error = null, List<string>? log = null) =>
        new(new GraphClient(new GraphClientOptions { Log = _ => { }, ConsentRules = rules }, http,
            token: (_, _) => Task.FromException<string>(error ?? new SignInNeededException("not consented",
                PermissionProblems.NotConsented([], "AADSTS65001", new PermissionContext("x"), mayNeedAdmin: true))),
            delay: (_, _) => Task.CompletedTask), Plain()) { Log = log is null ? null : log.Add };

    [Fact]
    public void A_permission_not_granted_is_said_so_and_graph_isnt_asked()
    {
        var http = new FakeHttp();
        var log = new List<string>();
        var read = Refusing(http, log: log).Rooms();
        Assert.Null(read.Rooms);
        Assert.Equal("Place.Read.All not consented (it may need an admin)", read.Why);
        Assert.StartsWith("run `calendar-report sign-in` at a console and accept the prompt; if Microsoft says \"Approval required\", ask IT", read.Fix);
        Assert.Empty(http.Seen);
        Assert.StartsWith("slots and rooms: the directory's meeting rooms: Place.Read.All not consented (it may need an admin) (AADSTS65001)",
            Assert.Single(log));
    }

    [Fact]
    public void An_admin_only_permission_says_so_with_the_request_for_it()
    {
        var rules = new ConsentRules { Types = new Dictionary<string, string> { ["Place.Read.All"] = "Admin" } };
        var read = Refusing(new FakeHttp(), rules).Rooms();
        Assert.Equal("Place.Read.All needs an admin's approval", read.Why);
        Assert.Equal($"ask IT to approve Place.Read.All (delegated, Microsoft Graph) for Microsoft Graph Command Line Tools, app id {M365Graph.Graph.CliClientId}",
            read.Fix);
    }

    [Fact]
    public void An_expired_sign_in_is_not_a_missing_permission()
    {
        var read = Refusing(new FakeHttp(), error: new SignInNeededException("The sign-in has expired.",
            PermissionProblems.FromMsal("invalid_grant", "BasicAction", "AADSTS700082: expired", [], new PermissionContext("x")))).Rooms();
        Assert.Equal("the sign-in has expired", read.Why);
        Assert.Equal("run `calendar-report sign-in` at a console", read.Fix);
    }

    [Fact]
    public void The_rooms_command_says_how_to_read_the_directorys()
    {
        const string rooms = "[[slots.rooms]]\nname = \"Room 3.A\"\naddress = \"room3.a@example.com\"\ncapacity = 4\nfloor = \"3\"\n";
        source.DirectoryRooms = null;
        source.DirectoryRoomsWhy = "Place.Read.All needs an admin's approval";
        source.DirectoryRoomsFix = "ask IT to approve Place.Read.All";
        var (_, output, _) = Run(Hourly + rooms, "rooms");
        Assert.Contains("1 room from the settings (Place.Read.All needs an admin's approval), in the order slots tries them:\n"
                        + "To read the directory's: ask IT to approve Place.Read.All.\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Graph_refusing_places_is_said_with_its_status_and_error()
    {
        var http = new FakeHttp();
        http.Reply(HttpStatusCode.Forbidden,
            "{\"error\": {\"code\": \"ErrorAccessDenied\", \"message\": \"Access is denied. Check credentials and try again.\"}}");
        var read = http.Source(Plain()).Rooms();
        Assert.Null(read.Rooms);
        Assert.Equal(Refused + ". Check credentials and try again", read.Why);

        var bare = new FakeHttp();
        bare.Reply(HttpStatusCode.Unauthorized, "not json");
        Assert.Equal("Graph refused /places with 401", bare.Source(Plain()).Rooms().Why);
    }

    [Fact]
    public void The_two_failures_read_differently_in_rooms_and_in_the_slots_note()
    {
        const string rooms = "[[slots.rooms]]\nname = \"Room 3.A\"\naddress = \"room3.a@example.com\"\ncapacity = 4\nfloor = \"3\"\n";
        source.DirectoryRooms = null;
        var (_, notGranted, _) = Run(Hourly + rooms, "rooms");
        Assert.Contains("1 room from the settings (Place.Read.All not granted), in the order slots tries them:", notGranted, StringComparison.Ordinal);
        Assert.Single(Build(Settings(Hourly + rooms)).Notes, n => n == "Room sizes from settings (Place.Read.All not granted).");

        source.DirectoryRooms = null;
        source.DirectoryRoomsWhy = Refused;
        var (_, refused, _) = Run(Hourly + rooms, "rooms");
        Assert.Contains($"1 room from the settings ({Refused}), in the order slots tries them:", refused, StringComparison.Ordinal);
        Assert.DoesNotContain("not granted", refused, StringComparison.Ordinal);
        Assert.Single(Build(Settings(Hourly + rooms)).Notes, n => n == $"Room sizes from settings ({Refused}).");
        Assert.Single(Build(Settings(Hourly)).Notes,
            n => n == $"No meeting rooms known: the directory's can't be read ({Refused}) and the settings list none ([[slots.rooms]]).");
    }

    // --- Settings ---

    [Theory]
    [InlineData("[slots]\nroom_list = \"rooms\"\n", "slots.room_list should be \"directory\" or \"listed\" (got \"rooms\")")]
    [InlineData("[slots]\nroom_list = 1\n", "slots.room_list should be \"directory\" or \"listed\" (got 1)")]
    [InlineData("[slots]\nroom_list = \"listed\"\n", "offers only the rooms in [[slots.rooms]], and there are none")]
    [InlineData("[[slots.rooms]]\naddress = \"a@example.com\"\npriority = \"high\"\n", "[[slots.rooms]] 1: priority should be \"normal\" or \"low\" (got \"high\")")]
    [InlineData("[[slots.rooms]]\naddress = \"a@example.com\"\npriority = true\n", "priority should be \"normal\" or \"low\"")]
    [InlineData("[[slots.rooms]]\nname = \"\"\naddress = \"a@example.com\"\n", "name should be a non-empty string")]
    public void Bad_room_list_and_priority_settings_are_named(string text, string message)
    {
        var error = Assert.Throws<UsageException>(() => Settings(text));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        var (code, _, err) = Run(text, "rooms");
        Assert.Equal(2, code);
        Assert.Contains(message, err, StringComparison.Ordinal);
    }

    [Fact]
    public void Room_list_and_priority_are_read()
    {
        var slots = Settings("[slots]\nroom_list = \"listed\"\n[[slots.rooms]]\naddress = \"a@example.com\"\npriority = \"low\"\n" +
            "[[slots.rooms]]\nname = \"B\"\naddress = \"b@example.com\"\n").Slots;
        Assert.Equal("listed", slots.RoomList);
        Assert.True(slots.Rooms[0].LowPriority);
        Assert.Equal("", slots.Rooms[0].Name);
        Assert.False(slots.Rooms[1].LowPriority);
        Assert.Equal("directory", Settings("").Slots.RoomList);
    }

    [Fact]
    public void The_settings_template_still_loads()
    {
        var path = Config.CreateDefault(Path.Combine(dir, "template.toml"));
        Assert.Contains("# room_list = \"directory\"", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Contains("# priority = \"low\"", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal("directory", Config.Load(path, _ => null).Slots.RoomList);
    }
}
