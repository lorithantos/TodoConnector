using System.Globalization;

namespace TodoMcp.Tests;

/// <summary>
/// Stepping a repeating task past missed occurrences, and the check that To Do kept the due date
/// asked for. The factory's clock is 2026-11-24 in Los Angeles, so "today" is 2026-11-24 and a
/// due date of midnight local is 08:00 UTC.
/// </summary>
public class SkipOverdueTests : IClassFixture<McpEndToEndTests.Factory>
{
    private readonly McpEndToEndTests.Factory factory;
    private readonly ToolClient tools;

    public SkipOverdueTests(McpEndToEndTests.Factory factory)
    {
        this.factory = factory;
        this.tools = new ToolClient(factory);
        factory.Graph.Script.Clear();
    }

    // ---- the stepping itself -----------------------------------------------------------------

    [Theory]
    [InlineData("daily", 2, null, "2026-11-21", "2026-11-24", "2026-11-25")]
    [InlineData("daily", 2, null, "2026-11-22", "2026-11-24", "2026-11-24")]
    [InlineData("daily", 1, null, "2026-11-20", "2026-11-24", "2026-11-24")]
    [InlineData("daily", 3, null, "2026-11-30", "2026-11-24", "2026-11-30")]
    [InlineData("weekly", 1, "saturday", "2026-11-21", "2026-11-24", "2026-11-28")]
    [InlineData("weekly", 2, "monday,wednesday", "2026-11-16", "2026-11-24", "2026-11-30")]
    [InlineData("weekly", 1, "monday,tuesday,wednesday,thursday,friday", "2026-11-20", "2026-11-28", "2026-11-30")]
    public void Daily_and_weekly_patterns_step_to_the_first_date_on_or_after_today(
        string type, int interval, string? days, string anchor, string from, string expected)
    {
        GraphRecurrencePattern pattern = new GraphRecurrencePattern
        {
            Type = type, Interval = interval, DaysOfWeek = days?.Split(',').ToList(), FirstDayOfWeek = days is null ? null : "sunday",
        };

        Assert.Equal(D(expected),
            Recurrence.NextOnOrAfter(pattern, D(anchor), D(from)));
    }

    [Theory]
    [InlineData("absoluteMonthly", 1, 31, null, "2026-10-31", "2026-11-02", "2026-11-30")]
    [InlineData("absoluteMonthly", 3, 15, null, "2026-01-15", "2026-02-01", "2026-04-15")]
    [InlineData("absoluteMonthly", 1, 15, null, "2026-10-15", "2026-11-15", "2026-11-15")]
    [InlineData("absoluteYearly", 1, 29, 2, "2024-02-29", "2024-03-01", "2025-02-28")]
    [InlineData("absoluteYearly", 2, 25, 11, "2022-11-25", "2026-11-24", "2026-11-25")]
    public void Monthly_and_yearly_patterns_step_by_whole_intervals_and_clamp_short_months(
        string type, int interval, int dayOfMonth, int? month, string anchor, string from, string expected)
    {
        GraphRecurrencePattern pattern = new GraphRecurrencePattern { Type = type, Interval = interval, DayOfMonth = dayOfMonth, Month = month };

        Assert.Equal(D(expected),
            Recurrence.NextOnOrAfter(pattern, D(anchor), D(from)));
    }

    [Fact]
    public void A_relative_pattern_is_not_stepped()
    {
        GraphRecurrencePattern pattern = new GraphRecurrencePattern { Type = "relativeMonthly", Interval = 1, DaysOfWeek = ["monday"], Index = "first" };

        Assert.Null(Recurrence.NextOnOrAfter(pattern, new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 24)));
    }

    [Fact]
    public void A_due_date_that_is_today_is_returned_as_it_is_even_for_a_pattern_it_cannot_step()
    {
        // The due date is an occurrence, so when it is not behind there is nothing to step.
        GraphRecurrencePattern pattern = new GraphRecurrencePattern { Type = "relativeMonthly", Interval = 1, DaysOfWeek = ["monday"], Index = "first" };

        Assert.Equal(new DateOnly(2026, 11, 2), Recurrence.NextOnOrAfter(pattern, new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 2)));
    }

    [Fact]
    public void Weekly_intervals_count_weeks_from_the_first_day_of_week_the_pattern_names()
    {
        // Every 2 weeks on Sun and Mon from Mon Nov 16. Weeks starting Monday put Sun Nov 22 in
        // the anchor's week; weeks starting Sunday would put it in the skipped week and give Nov 29.
        GraphRecurrencePattern pattern = new GraphRecurrencePattern
        {
            Type = "weekly", Interval = 2, DaysOfWeek = ["sunday", "monday"], FirstDayOfWeek = "monday",
        };

        Assert.Equal(D("2026-11-22"), Recurrence.NextOnOrAfter(pattern, D("2026-11-16"), D("2026-11-22")));
    }

    // ---- skip_overdue ------------------------------------------------------------------------

    private const string EveryTwoDays = """{"pattern":{"type":"daily","interval":2},"range":{"type":"noEnd","startDate":"2026-11-21"}}""";

    private void ScriptGroceries()
    {
        this.factory.Graph.Script["GET /v1.0/me/todo/lists/L2/tasks"] = _ => $$"""
            {"value":[
              {{TaskJson("R1", "Jump rope", "2026-11-21", EveryTwoDays)}},
              {{TaskJson("N1", "Return library book", "2026-11-22", null)}},
              {{TaskJson("X1", "Book club", "2026-11-02", """{"pattern":{"type":"relativeMonthly","interval":1,"daysOfWeek":["monday"],"index":"first"},"range":{"type":"noEnd","startDate":"2026-11-02"}}""")}},
              {{TaskJson("F1", "Stretch", "2026-11-30", EveryTwoDays)}},
              {{TaskJson("D1", "Read", "2026-11-24", EveryTwoDays)}}
            ]}
            """;
    }

    [Fact]
    public async Task Preview_lists_what_would_move_and_changes_nothing()
    {
        this.ScriptGroceries();
        int mark = this.tools.Mark();

        JsonElement view = ToolClient.Payload(await this.tools.Call("skip_overdue", new { list = "Groceries" }));

        Assert.DoesNotContain(this.tools.Since(mark), r => r.Method != "GET");
        Assert.False(view.GetProperty("applied").GetBoolean());
        JsonElement moved = Assert.Single(view.GetProperty("skipped").EnumerateArray());
        Assert.Equal("R1", moved.GetProperty("id").GetString());
        Assert.Equal("2026-11-21", moved.GetProperty("wasDue").GetString());
        Assert.Equal("2026-11-25", moved.GetProperty("nowDue").GetString());
        Assert.Equal("X1", Assert.Single(view.GetProperty("cannotSkip").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal("N1", Assert.Single(view.GetProperty("notRepeating").EnumerateArray()).GetProperty("id").GetString());
        Assert.Contains("apply=true", view.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Apply_moves_the_due_date_and_the_range_start_without_completing_the_task()
    {
        this.ScriptGroceries();
        this.factory.Graph.Script["PATCH /v1.0/me/todo/lists/L2/tasks/R1"] = body => EchoDue("R1", body);
        int mark = this.tools.Mark();

        JsonElement view = ToolClient.Payload(await this.tools.Call("skip_overdue", new { list = "Groceries", apply = true }));

        JsonElement patch = ToolClient.Body(Assert.Single(this.tools.Since(mark), r => r.Method == "PATCH"));
        Assert.Equal("2026-11-25T00:00:00", patch.GetProperty("dueDateTime").GetProperty("dateTime").GetString());
        Assert.Equal("2026-11-25", patch.GetProperty("recurrence").GetProperty("range").GetProperty("startDate").GetString());
        Assert.Equal(2, patch.GetProperty("recurrence").GetProperty("pattern").GetProperty("interval").GetInt32());
        Assert.False(patch.TryGetProperty("status", out _), "skipping must not mark the task done");
        JsonElement moved = Assert.Single(view.GetProperty("skipped").EnumerateArray());
        Assert.Equal("2026-11-25", moved.GetProperty("nowDue").GetString());
        Assert.False(moved.TryGetProperty("note", out _), "a move that landed as asked carries no note");
        Assert.True(view.GetProperty("applied").GetBoolean());
    }

    [Fact]
    public async Task A_graph_refusal_on_one_task_is_reported_and_the_rest_still_move()
    {
        this.factory.Graph.Script["GET /v1.0/me/todo/lists/L2/tasks"] = _ => $$"""
            {"value":[{{TaskJson("R1", "Jump rope", "2026-11-21", EveryTwoDays)}},{{TaskJson("R2", "Pushups", "2026-11-23", EveryTwoDays)}}]}
            """;
        this.factory.Graph.Script["PATCH /v1.0/me/todo/lists/L2/tasks/R2"] = body => EchoDue("R2", body);

        // R1's PATCH is not scripted, so the fake answers 404.
        JsonElement view = ToolClient.Payload(await this.tools.Call("skip_overdue", new { list = "Groceries", apply = true }));

        Assert.Equal("R2", Assert.Single(view.GetProperty("skipped").EnumerateArray()).GetProperty("id").GetString());
        JsonElement failed = Assert.Single(view.GetProperty("cannotSkip").EnumerateArray());
        Assert.Equal("R1", failed.GetProperty("id").GetString());
        Assert.StartsWith("Not moved: Microsoft Graph returned 404", failed.GetProperty("note").GetString());
    }

    [Fact]
    public async Task Every_list_is_searched_when_none_is_named()
    {
        this.ScriptGroceries();

        JsonElement view = ToolClient.Payload(await this.tools.Call("skip_overdue", new { }));

        // T1 in Tasks is overdue since 2020 and does not repeat.
        Assert.Contains(view.GetProperty("notRepeating").EnumerateArray(), t => t.GetProperty("id").GetString() == "T1");
        Assert.Contains(view.GetProperty("skipped").EnumerateArray(), t => t.GetProperty("id").GetString() == "R1");
    }

    // ---- the due-date hold on create_task ----------------------------------------------------

    [Fact]
    public async Task A_repeating_task_To_Do_moves_is_set_back_to_the_date_asked_for_and_the_result_says_so()
    {
        // What To Do did on 2026-11-25: every 2 days from Nov 26 came back due Nov 27.
        this.factory.Graph.Script["POST /v1.0/me/todo/lists/L2/tasks"] = _ =>
            TaskJson("J1", "Jump rope", "2026-11-27", """{"pattern":{"type":"daily","interval":2},"range":{"type":"noEnd","startDate":"2026-11-26"}}""");
        this.factory.Graph.Script["PATCH /v1.0/me/todo/lists/L2/tasks/J1"] = body => EchoDue("J1", body);
        int mark = this.tools.Mark();

        JsonElement view = ToolClient.Payload(await this.tools.Call("create_task",
            new { title = "Jump rope", list = "Groceries", due_date = "2026-11-26", repeat = "daily", repeat_every = 2 }));

        JsonElement patch = ToolClient.Body(Assert.Single(this.tools.Since(mark), r => r.Method == "PATCH"));
        Assert.Equal("2026-11-26T00:00:00", patch.GetProperty("dueDateTime").GetProperty("dateTime").GetString());
        Assert.Equal("2026-11-26", patch.GetProperty("recurrence").GetProperty("range").GetProperty("startDate").GetString());
        Assert.Equal("2026-11-26 Thu", view.GetProperty("due").GetString());
        Assert.Contains("first put this on 2026-11-27; it was set back to 2026-11-26", view.GetProperty("note").GetString());
    }

    [Fact]
    public async Task When_To_Do_keeps_moving_it_the_result_says_which_date_stuck()
    {
        string shifted = TaskJson("J2", "Jump rope", "2026-11-27", """{"pattern":{"type":"daily","interval":2},"range":{"type":"noEnd","startDate":"2026-11-26"}}""");
        this.factory.Graph.Script["POST /v1.0/me/todo/lists/L2/tasks"] = _ => shifted;
        this.factory.Graph.Script["PATCH /v1.0/me/todo/lists/L2/tasks/J2"] = _ => shifted;
        int mark = this.tools.Mark();

        JsonElement view = ToolClient.Payload(await this.tools.Call("create_task",
            new { title = "Jump rope", list = "Groceries", due_date = "2026-11-26", repeat = "daily", repeat_every = 2 }));

        Assert.Single(this.tools.Since(mark), r => r.Method == "PATCH");
        Assert.Equal("2026-11-27 Fri", view.GetProperty("due").GetString());
        Assert.Contains("Asked for 2026-11-26, but To Do keeps this on 2026-11-27", view.GetProperty("note").GetString());
    }

    [Fact]
    public async Task A_repeating_task_that_lands_where_asked_is_not_touched_again()
    {
        this.factory.Graph.Script["POST /v1.0/me/todo/lists/L2/tasks"] = body => EchoDue("J3", body);
        int mark = this.tools.Mark();

        JsonElement view = ToolClient.Payload(await this.tools.Call("create_task",
            new { title = "Pushups", list = "Groceries", due_date = "2026-11-26", repeat = "daily" }));

        Assert.DoesNotContain(this.tools.Since(mark), r => r.Method == "PATCH");
        Assert.False(view.TryGetProperty("note", out _), "a task that landed as asked carries no note");
    }

    [Fact]
    public async Task Update_with_repeat_gets_the_same_hold()
    {
        this.factory.Graph.Script["PATCH /v1.0/me/todo/lists/L2/tasks/J4"] = body =>
            JsonDocument.Parse(body!).RootElement.TryGetProperty("title", out _)
                ? TaskJson("J4", "Jump rope", "2026-11-27", EveryTwoDays)
                : EchoDue("J4", body);
        int mark = this.tools.Mark();

        JsonElement view = ToolClient.Payload(await this.tools.Call("update_task",
            new { list_id = "L2", task_id = "J4", title = "Jump rope", due_date = "2026-11-26", repeat = "daily", repeat_every = 2 }));

        Assert.Equal(2, this.tools.Since(mark).Count(r => r.Method == "PATCH"));
        Assert.Equal("2026-11-26 Thu", view.GetProperty("due").GetString());
        Assert.Contains("set back to 2026-11-26", view.GetProperty("note").GetString());
    }

    // ---- fakes -------------------------------------------------------------------------------

    private static DateOnly D(string value) => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A task as Graph returns it: due at midnight Los Angeles, which is 08:00 UTC in November.</summary>
    private static string TaskJson(string id, string title, string localDue, string? recurrence) =>
        $$"""
        {"id":"{{id}}","title":"{{title}}","status":"notStarted","importance":"normal",
         "dueDateTime":{"dateTime":"{{localDue}}T08:00:00.0000000","timeZone":"UTC"}{{(recurrence is null ? "" : $",\"recurrence\":{recurrence}")}}}
        """;

    /// <summary>A task whose due date and recurrence are whatever the request asked for.</summary>
    private static string EchoDue(string id, string? body)
    {
        using JsonDocument doc = JsonDocument.Parse(body!);
        string due = doc.RootElement.GetProperty("dueDateTime").GetProperty("dateTime").GetString()![..10];
        string recurrence = doc.RootElement.GetProperty("recurrence").GetRawText();
        return TaskJson(id, "echo", due, recurrence);
    }
}
