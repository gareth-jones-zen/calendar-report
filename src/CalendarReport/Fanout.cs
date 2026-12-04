using System.Runtime.ExceptionServices;

namespace CalendarReport;

/// <summary>Reads for several people at once (0.15.0): at most <see cref="Width"/> at a time, each result taken in the
/// people's order, so what's printed is exactly what reading them one by one printed.
///
/// <para>A read that failed throws when its result is taken, where reading one by one
/// would have thrown it, so the failure reported is the same one; the reads after it have been made, but nothing is
/// written, so that costs only the calls. Reads only: nothing that writes goes through here.</para>
///
/// <para>Outlook's requests (calendars, free/busy, a series' pattern) are still capped by background-tools-lib at three
/// in flight across every tool's process (M365Graph's OutlookLimiter, a slot held for the HTTP call alone): with four
/// people at once, at most three of their calendar calls are on the wire, and the fourth waits its turn (a wait over
/// 5 s is logged); fewer when a background tool holds a slot. Directory look-ups (/users, /me) aren't Outlook's, so all
/// four go at once. Four rather than three keeps a slot busy while another worker reads its reply.</para></summary>
public static class Fanout
{
    /// <summary>How many people are read at once.</summary>
    public const int Width = 4;

    /// <summary>Each item read, at most <paramref name="width"/> at once; the results (or their failures) by index.</summary>
    public static Reads<TResult> Read<T, TResult>(IReadOnlyList<T> items, Func<T, TResult> read, int width = Width)
    {
        var results = new TResult[items.Count];
        var errors = new ExceptionDispatchInfo?[items.Count];
        void One(int i)
        {
            try
            {
                results[i] = read(items[i]);
            }
            catch (Exception error)
            {
                errors[i] = ExceptionDispatchInfo.Capture(error);
            }
        }
        if (items.Count <= 1 || width <= 1)
            for (var i = 0; i < items.Count; i++)
                One(i);
        else
            Parallel.For(0, items.Count, new ParallelOptions { MaxDegreeOfParallelism = width }, One);
        return new Reads<TResult>(results, errors);
    }

    /// <summary>Each item read, at most <paramref name="width"/> at once, in order; the first failure in that order thrown.</summary>
    public static List<TResult> All<T, TResult>(IReadOnlyList<T> items, Func<T, TResult> read, int width = Width)
    {
        var reads = Read(items, read, width);
        return Enumerable.Range(0, items.Count).Select(i => reads[i]).ToList();
    }
}

/// <summary>What <see cref="Fanout.Read{T, TResult}"/> read: item i's result, or its failure thrown again.</summary>
public sealed class Reads<T>
{
    private readonly T[] results;
    private readonly ExceptionDispatchInfo?[] errors;

    internal Reads(T[] results, ExceptionDispatchInfo?[] errors)
    {
        this.results = results;
        this.errors = errors;
    }

    public int Count => results.Length;

    public T this[int index]
    {
        get
        {
            errors[index]?.Throw();
            return results[index];
        }
    }
}
