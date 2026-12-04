namespace CalendarReport.Tests;

/// <summary>0.15.0: people are read four at a time, and what's printed is what reading them one by one printed.</summary>
public sealed class FanoutTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "calendar-report-fanout-" + Guid.NewGuid().ToString("N"));

    public FanoutTests() => Directory.CreateDirectory(dir);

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

    [Fact]
    public void Results_come_back_in_the_items_order_with_at_most_four_at_once()
    {
        var inFlight = 0;
        var most = 0;
        var gate = new Lock();
        var items = Enumerable.Range(0, 12).ToList();
        var results = Fanout.All(items, i =>
        {
            var now = Interlocked.Increment(ref inFlight);
            lock (gate)
                most = Math.Max(most, now);
            Thread.Sleep(i % 3 == 0 ? 60 : 20);   // the slow ones finish last
            Interlocked.Decrement(ref inFlight);
            return i * 10;
        });
        Assert.Equal(items.Select(i => i * 10), results);
        Assert.InRange(most, 2, Fanout.Width);
    }

    [Fact]
    public void The_first_failure_in_the_items_order_is_the_one_thrown_even_when_a_later_one_failed_sooner()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Fanout.All(new[] { 0, 1, 2, 3 }, i =>
        {
            if (i == 1)
            {
                Thread.Sleep(80);
                throw new InvalidOperationException("one");
            }
            if (i == 3)
                throw new InvalidOperationException("three");
            return i;
        }));
        Assert.Equal("one", error.Message);
    }

    [Fact]
    public void A_failure_keeps_its_own_stack_and_a_taken_result_before_it_is_still_there()
    {
        var reads = Fanout.Read(new[] { "a", "b" }, s => s == "b" ? throw new UsageException("No b") : s.ToUpperInvariant());
        Assert.Equal("A", reads[0]);
        var error = Assert.Throws<UsageException>(() => reads[1]);
        Assert.Contains(nameof(A_failure_keeps_its_own_stack_and_a_taken_result_before_it_is_still_there), error.StackTrace);
    }

    [Fact]
    public void One_item_or_a_width_of_one_is_read_on_the_callers_thread()
    {
        var caller = Environment.CurrentManagedThreadId;
        Assert.Equal([caller], Fanout.All(new[] { 1 }, _ => Environment.CurrentManagedThreadId));
        Assert.All(Fanout.All(new[] { 1, 2, 3 }, _ => Environment.CurrentManagedThreadId, width: 1), id => Assert.Equal(caller, id));
    }

    private static FakeSource Eight()
    {
        var source = new FakeSource { ReadDelay = TimeSpan.FromMilliseconds(40) };
        for (var i = 1; i <= 8; i++)
        {
            var address = $"p{i}@example.com";
            source.People[address] = new(address, $"Person {i}");
            source.Calendars[address] = [FakeSource.Item($"2026-11-17T{8 + i:00}:00", $"2026-11-17T{8 + i:00}:30", $"Meeting {i}") with { FreeBusy = false }];
        }
        return source;
    }

    [Fact]
    public void A_report_reads_four_calendars_at_once_and_lists_people_in_the_order_asked()
    {
        var source = Eight();
        var people = Enumerable.Range(1, 8).Reverse().Select(i => source.People[$"p{i}@example.com"]).ToList();
        var report = Reports.Read(people, source, new DateTime(2026, 11, 17), new DateTime(2026, 11, 18), "UTC", true, false, false);
        Assert.Equal(people.Select(p => p.Address), report.People.Select(p => p.Person.Address));
        Assert.Equal(people.Select(p => $"Meeting {p.Address[1]}"), report.People.Select(p => p.Events!.Single().Subject));
        Assert.InRange(source.MostAtOnce, 2, Fanout.Width);
    }

    [Fact]
    public void A_report_prints_the_same_whether_its_people_are_read_slowly_or_quickly()
    {
        string Table(TimeSpan delay)
        {
            var source = Eight();
            source.ReadDelay = delay;
            var people = Enumerable.Range(1, 8).Select(i => source.People[$"p{i}@example.com"]).ToList();
            return Reports.Json(Reports.Read(people, source, new DateTime(2026, 11, 17), new DateTime(2026, 11, 18), "UTC", true, false, false));
        }
        Assert.Equal(Table(TimeSpan.Zero), Table(TimeSpan.FromMilliseconds(30)));
    }

    [Fact]
    public void Each_name_is_looked_up_once_four_at_a_time_and_the_first_unknown_in_order_is_reported()
    {
        var source = Eight();
        var path = Path.Combine(dir, "config.toml");
        File.WriteAllText(path, "time_zone = \"GMT Standard Time\"\n[groups]\nall = [" +
            string.Join(", ", Enumerable.Range(1, 8).Select(i => $"\"p{i}@example.com\"")) + "]\n");
        var config = Config.Load(path);

        var people = Reports.People(["all", "p3@example.com", "all"], config, source);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"p{i}@example.com"), people.Select(p => p.Address));
        Assert.Equal(8, source.Resolved.Count);
        Assert.Equal(source.Resolved.Distinct(), source.Resolved);
        Assert.InRange(source.MostAtOnce, 2, Fanout.Width);

        var error = Assert.Throws<UsageException>(() => Reports.People(["p1@example.com", "Yan", "p2@example.com", "Zed"], config, source));
        Assert.Contains("'Yan'", error.Message);
    }
}
