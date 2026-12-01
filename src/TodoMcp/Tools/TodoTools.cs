using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace TodoMcp.Tools;

[McpServerToolType]
public sealed class TodoTools(GraphTodoClient graph, TodoClock clock, ILogger<TodoTools> logger)
{
    [McpServerTool(Name = "get_agenda", ReadOnly = true, Idempotent = true)]
    [Description("""
        The agenda. Returns today's date and time, then open tasks from every list that are
        overdue, due today, due in the next days_ahead days, have a reminder coming up, or are
        marked important with no due date. Call this when the user asks what they should be doing
        or what's on their list, not unprompted.
        """)]
    public async Task<AgendaView> GetAgenda(
        [Description("How many days ahead to look. Default 7.")] int days_ahead = 7,
        CancellationToken ct = default) => await Run(async () =>
    {
        List<GraphTaskList> lists = await graph.GetListsAsync(ct);
        List<ListedTask> all = new List<ListedTask>();
        foreach (GraphTaskList list in lists)
        {
            List<GraphTask> tasks = await graph.GetTasksAsync(list.Id, includeCompleted: false, max: 500, ct);
            all.AddRange(tasks.Select(t => new ListedTask(t, list)));
        }
        return TaskViews.BuildAgenda(all, clock, Math.Clamp(days_ahead, 0, 60));
    });

    [McpServerTool(Name = "list_task_lists", ReadOnly = true, Idempotent = true)]
    [Description("Lists the user's To Do lists (\"Tasks\" is the default list).")]
    public async Task<List<ListView>> ListTaskLists(CancellationToken ct = default) => await Run(async () =>
        (await graph.GetListsAsync(ct))
            .Select(l => new ListView(l.Id, l.DisplayName, l.WellknownListName == "defaultList", l.IsShared))
            .ToList());

    [McpServerTool(Name = "list_tasks", ReadOnly = true, Idempotent = true)]
    [Description("Lists tasks in one To Do list. Open tasks only unless include_completed is true.")]
    public async Task<List<TaskView>> ListTasks(
        [Description("List name (case-insensitive) or id. Omit for the default \"Tasks\" list.")] string? list = null,
        [Description("Also return completed tasks.")] bool include_completed = false,
        [Description("Maximum number of tasks to return. Default 50.")] int max = 50,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList target = await this.ResolveListAsync(list, ct);
        List<GraphTask> tasks = await graph.GetTasksAsync(target.Id, include_completed, Math.Clamp(max, 1, 500), ct);
        return tasks.Select(t => TaskViews.ToView(t, target, clock)).ToList();
    });

    [McpServerTool(Name = "get_task", ReadOnly = true, Idempotent = true)]
    [Description("One task with its steps (checklist items) and their ids, for add_step / update_step / delete_step.")]
    public async Task<TaskView> GetTask(
        [Description("The list id the task is in.")] string list_id,
        [Description("The task id.")] string task_id,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        return await this.ReadWithStepsAsync(list, task_id, ct);
    });

    [McpServerTool(Name = "create_task")]
    [Description("""
        Adds a task to a To Do list. To make it repeat, pass repeat; a repeating task always has a
        due date, and without due_date it is due today.
        """)]
    public async Task<TaskView> CreateTask(
        [Description("Task title.")] string title,
        [Description("List name or id. Omit for the default \"Tasks\" list.")] string? list = null,
        [Description("Due date in the user's time zone, formatted yyyy-MM-dd.")] string? due_date = null,
        [Description("Reminder in the user's local time, formatted yyyy-MM-ddTHH:mm.")] string? reminder = null,
        [Description("\"low\", \"normal\" or \"high\". Default normal.")] string? importance = null,
        [Description("Plain-text notes.")] string? notes = null,
        [Description("Make it repeat: \"daily\", \"weekdays\", \"weekly\", \"monthly\" or \"yearly\". Repeats from the due date.")] string? repeat = null,
        [Description("Repeat every N days/weeks/months/years. Default 1.")] int repeat_every = 1,
        [Description("For repeat=weekly: the days, e.g. \"mon,wed\". Default: the due date's weekday.")] string? repeat_on = null,
        CancellationToken ct = default) => await Run(async () =>
    {
        RequireRepeatFor(repeat, repeat_every, repeat_on);
        GraphTaskList target = await this.ResolveListAsync(list, ct);
        Dictionary<string, object> body = new Dictionary<string, object> { ["title"] = title };
        DateOnly? due = due_date is null ? null : TodoClock.ParseDate(due_date, nameof(due_date));
        string? note = null;
        if (repeat is not null && due is null)
        {
            due = clock.Today;
            note = DueTodayNote(clock.Today);
        }

        if (due is { } dueDate)
        {
            body["dueDateTime"] = clock.DueDate(dueDate);
        }

        GraphRecurrence? recurrence = null;
        if (repeat is not null)
        {
            recurrence = Recurrence.Build(repeat, repeat_every, repeat_on, due!.Value);
            body["recurrence"] = recurrence;
        }

        if (reminder is not null)
        {
            body["reminderDateTime"] = clock.LocalDateTime(TodoClock.ParseLocalDateTime(reminder, nameof(reminder)));
            body["isReminderOn"] = true;
        }
        if (importance is not null)
        {
            body["importance"] = ParseImportance(importance);
        }

        if (notes is not null)
        {
            body["body"] = new GraphItemBody { Content = notes, ContentType = "text" };
        }

        GraphTask created = await graph.CreateTaskAsync(target.Id, body, ct);
        if (recurrence is not null)
        {
            HeldDue held = await this.HoldDueAsync(target, created, due!.Value, recurrence, ct);
            created = held.Task;
            note = JoinNotes(note, held.Note);
        }

        return TaskViews.ToView(created, target, clock) with { Note = note };
    });

    [McpServerTool(Name = "update_task", Idempotent = true)]
    [Description("""
        Changes a task. Only the fields you pass are changed. Use clear_due_date / clear_reminder /
        clear_recurrence to remove them, and status to reopen a completed task. To change a task,
        update it here rather than deleting and recreating it.
        """)]
    public async Task<TaskView> UpdateTask(
        [Description("The list id the task is in (from a previous result).")] string list_id,
        [Description("The task id.")] string task_id,
        [Description("New title.")] string? title = null,
        [Description("New due date, yyyy-MM-dd.")] string? due_date = null,
        [Description("New reminder, local time, yyyy-MM-ddTHH:mm.")] string? reminder = null,
        [Description("\"low\", \"normal\" or \"high\".")] string? importance = null,
        [Description("Replaces the notes.")] string? notes = null,
        [Description("\"notStarted\", \"inProgress\", \"completed\", \"waitingOnOthers\" or \"deferred\".")] string? status = null,
        [Description("Remove the due date.")] bool clear_due_date = false,
        [Description("Turn the reminder off.")] bool clear_reminder = false,
        [Description("Make it repeat: \"daily\", \"weekdays\", \"weekly\", \"monthly\" or \"yearly\". Repeats from the due date.")] string? repeat = null,
        [Description("Repeat every N days/weeks/months/years. Default 1.")] int repeat_every = 1,
        [Description("For repeat=weekly: the days, e.g. \"mon,wed\". Default: the due date's weekday.")] string? repeat_on = null,
        [Description("Stop the task repeating.")] bool clear_recurrence = false,
        CancellationToken ct = default) => await Run(async () =>
    {
        RequireRepeatFor(repeat, repeat_every, repeat_on);
        if (repeat is not null && clear_recurrence)
        {
            throw new ArgumentException("Pass repeat or clear_recurrence, not both.");
        }

        if (repeat is not null && clear_due_date)
        {
            throw new ArgumentException("A repeating task needs a due date: drop clear_due_date, or pass clear_recurrence instead of repeat.");
        }

        Dictionary<string, object?> patch = new Dictionary<string, object?>();
        if (title is not null)
        {
            patch["title"] = title;
        }

        if (clear_due_date)
        {
            patch["dueDateTime"] = null;
        }
        else if (due_date is not null)
        {
            patch["dueDateTime"] = clock.DueDate(TodoClock.ParseDate(due_date, nameof(due_date)));
        }

        if (clear_reminder)
        {
            patch["isReminderOn"] = false;
            patch["reminderDateTime"] = null;
        }
        else if (reminder is not null)
        {
            patch["reminderDateTime"] = clock.LocalDateTime(TodoClock.ParseLocalDateTime(reminder, nameof(reminder)));
            patch["isReminderOn"] = true;
        }
        if (importance is not null)
        {
            patch["importance"] = ParseImportance(importance);
        }

        if (notes is not null)
        {
            patch["body"] = new GraphItemBody { Content = notes, ContentType = "text" };
        }

        if (status is not null)
        {
            patch["status"] = ParseStatus(status);
        }

        if (clear_recurrence)
        {
            patch["recurrence"] = null;
        }

        if (patch.Count == 0 && repeat is null)
        {
            throw new ArgumentException("Nothing to change: pass at least one field.");
        }

        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        string? note = null;
        GraphRecurrence? recurrence = null;
        DateOnly? wanted = null;
        DateOnly? newDue = clear_due_date || due_date is null ? null : TodoClock.ParseDate(due_date, nameof(due_date));

        // A schedule change on a task that already repeats has to go through PatchRepeatingAsync,
        // so read the task first to know whether it does.
        GraphTask? current = (newDue is not null || repeat is not null) && !clear_recurrence
            ? await graph.GetTaskAsync(list.Id, task_id, ct)
            : null;
        if (repeat is not null)
        {
            // The pattern repeats from the due date: the one passed, else the task's own, else today.
            DateOnly? start = newDue ?? clock.ToLocalDate(current!.DueDateTime);
            if (start is null)
            {
                start = clock.Today;
                patch["dueDateTime"] = clock.DueDate(clock.Today);
                note = DueTodayNote(clock.Today);
            }

            recurrence = Recurrence.Build(repeat, repeat_every, repeat_on, start.Value);
            patch["recurrence"] = recurrence;
            wanted = start;
        }
        else if (newDue is not null && current?.Recurrence is { } repeating)
        {
            // A new date for a repeating task restarts its pattern from that date, as DuePatch does.
            recurrence = Recurrence.Normalize(repeating);
            recurrence.Range.StartDate = Day(newDue.Value);
            patch["recurrence"] = recurrence;
            wanted = newDue;
        }

        GraphTask updated = current?.Recurrence is { } was
            ? await this.PatchRepeatingAsync(list.Id, task_id, patch, was, ct)
            : await graph.UpdateTaskAsync(list.Id, task_id, patch, ct);
        if (recurrence is not null)
        {
            HeldDue held = await this.HoldDueAsync(list, updated, wanted!.Value, recurrence, ct);
            updated = held.Task;
            note = JoinNotes(note, held.Note);
        }

        return TaskViews.ToView(updated, list, clock) with { Note = note };
    });

    [McpServerTool(Name = "skip_overdue")]
    [Description("""
        Skips missed occurrences: moves each overdue repeating task to its next due date on or after
        today, without marking it done, so nothing is recorded as finished that wasn't. Overdue
        tasks that do not repeat are listed and left where they are. Call it with apply=false (the
        default) first and show the user what would move; call it again with apply=true only once
        they agree.
        """)]
    public async Task<SkipView> SkipOverdue(
        [Description("List name (case-insensitive) or id. Omit for every list.")] string? list = null,
        [Description("false (default): only report what would move. true: move them.")] bool apply = false,
        CancellationToken ct = default) => await Run(async () =>
    {
        List<GraphTaskList> lists = list is null ? await graph.GetListsAsync(ct) : [await this.ResolveListAsync(list, ct)];
        DateOnly today = clock.Today;
        List<SkippedTaskView> skipped = new List<SkippedTaskView>();
        List<SkippedTaskView> cannot = new List<SkippedTaskView>();
        List<TaskView> notRepeating = new List<TaskView>();

        foreach (GraphTaskList taskList in lists)
        {
            List<GraphTask> open = await graph.GetTasksAsync(taskList.Id, includeCompleted: false, max: 500, ct);
            foreach (GraphTask task in open)
            {
                if (clock.ToLocalDate(task.DueDateTime) is not { } due || due >= today)
                {
                    continue;
                }

                if (task.Recurrence is null)
                {
                    notRepeating.Add(TaskViews.ToView(task, taskList, clock));
                    continue;
                }

                SkippedTaskView row = new SkippedTaskView(
                    taskList.Id, taskList.DisplayName, task.Id, task.Title, Recurrence.Describe(task.Recurrence), Day(due), null, null);
                if (Recurrence.NextOnOrAfter(task.Recurrence.Pattern, due, today) is not { } next)
                {
                    cannot.Add(row with { Note = $"Its pattern ({task.Recurrence.Pattern.Type}) is not one this can step; change it in To Do." });
                    continue;
                }

                if (!apply)
                {
                    skipped.Add(row with { NowDue = Day(next) });
                    continue;
                }

                try
                {
                    GraphTask moved = await this.PatchRepeatingAsync(taskList.Id, task.Id, this.DuePatch(next, task.Recurrence), task.Recurrence, ct);
                    HeldDue held = await this.HoldDueAsync(taskList, moved, next, task.Recurrence, ct);
                    DateOnly? landed = clock.ToLocalDate(held.Task.DueDateTime) ?? next;
                    skipped.Add(row with { NowDue = Day(landed.Value), Note = held.Note });
                }
                catch (GraphRequestException e)
                {
                    cannot.Add(row with { Note = $"Not moved: {e.Message}" });
                }
            }
        }

        string summary = apply
            ? $"Moved {skipped.Count} repeating task(s); none were marked done."
            : $"Nothing has changed yet. {skipped.Count} repeating task(s) would move. Show the user this list and call skip_overdue again with apply=true once they agree.";
        return new SkipView(Day(today), apply, skipped, cannot, notRepeating, summary);
    });

    [McpServerTool(Name = "complete_task", Idempotent = true)]
    [Description("Marks a task as completed.")]
    public async Task<TaskView> CompleteTask(
        [Description("The list id the task is in.")] string list_id,
        [Description("The task id.")] string task_id,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        GraphTask updated = await graph.UpdateTaskAsync(list.Id, task_id, new { status = "completed" }, ct);
        return TaskViews.ToView(updated, list, clock);
    });

    [McpServerTool(Name = "create_task_list")]
    [Description("Creates a new To Do list.")]
    public async Task<ListView> CreateTaskList(
        [Description("Name of the new list.")] string name,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList created = await graph.CreateListAsync(name, ct);
        return new ListView(created.Id, created.DisplayName, false, created.IsShared);
    });

    [McpServerTool(Name = "rename_task_list", Idempotent = true)]
    [Description("Renames a To Do list. The built-in \"Tasks\" and \"Flagged email\" lists cannot be renamed.")]
    public async Task<ListView> RenameTaskList(
        [Description("List name (case-insensitive) or id.")] string list,
        [Description("The new name.")] string new_name,
        CancellationToken ct = default) => await Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(new_name))
        {
            throw new ArgumentException("new_name must not be empty.");
        }

        GraphTaskList target = await this.ResolveListAsync(list, ct);
        RefuseBuiltIn(target, "renamed");
        GraphTaskList renamed = await graph.RenameListAsync(target.Id, new_name.Trim(), ct);
        return new ListView(renamed.Id, renamed.DisplayName, false, renamed.IsShared);
    });

    [McpServerTool(Name = "delete_task_list", Destructive = true)]
    [Description("""
        Deletes a To Do list and every task in it. Cannot be undone. Confirm with the user first,
        naming the list, unless they named it themselves in this request. The built-in "Tasks" and
        "Flagged email" lists cannot be deleted.
        """)]
    public async Task<DeletedListView> DeleteTaskList(
        [Description("List name (case-insensitive) or id.")] string list,
        CancellationToken ct = default) => await Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            throw new ArgumentException("Name the list to delete.");
        }

        GraphTaskList target = await this.ResolveListAsync(list, ct);
        RefuseBuiltIn(target, "deleted");
        List<GraphTask> open = await graph.GetTasksAsync(target.Id, includeCompleted: false, max: int.MaxValue, ct);
        await graph.DeleteListAsync(target.Id, ct);
        return new DeletedListView(target.Id, target.DisplayName, open.Count);
    });

    [McpServerTool(Name = "delete_task", Destructive = true)]
    [Description("""
        Deletes a task and its steps. Cannot be undone. Confirm with the user first, naming the task,
        unless they named it themselves in this request. To change a task, use update_task instead;
        to finish one, complete_task.
        """)]
    public async Task<DeletedTaskView> DeleteTask(
        [Description("The list id the task is in.")] string list_id,
        [Description("The task id.")] string task_id,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        GraphTask doomed = await graph.GetTaskAsync(list.Id, task_id, ct);
        await graph.DeleteTaskAsync(list.Id, doomed.Id, ct);
        return new DeletedTaskView(list.Id, list.DisplayName, doomed.Id, doomed.Title);
    });

    [McpServerTool(Name = "move_task", Destructive = true)]
    [Description("""
        Moves a task, with its steps, to another list. Graph has no move, so this copies the task
        into the other list and then deletes the original; the task gets a new id. Confirm with the
        user first, naming the task and both lists, unless they named them in this request.
        """)]
    public async Task<TaskView> MoveTask(
        [Description("The list id the task is in now.")] string list_id,
        [Description("The task id.")] string task_id,
        [Description("The list to move it to: name (case-insensitive) or id.")] string to_list,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList from = await this.ResolveListAsync(list_id, ct);
        GraphTaskList to = await this.ResolveListAsync(to_list, ct);
        if (from.Id == to.Id)
        {
            throw new ArgumentException($"The task is already in '{from.DisplayName}'; name a different list.");
        }

        GraphTask original = await graph.GetTaskAsync(from.Id, task_id, ct);
        List<GraphChecklistItem> steps = await graph.GetStepsAsync(from.Id, original.Id, ct);
        GraphTask copy = await graph.CreateTaskAsync(to.Id, CopyOf(original), ct);

        // From here on the task exists twice. The original is deleted only after the copy and
        // every step exist, and any failure says exactly what is where.
        List<GraphChecklistItem> copiedSteps = new List<GraphChecklistItem>();
        try
        {
            foreach (GraphChecklistItem step in steps)
            {
                object stepBody = new { displayName = step.DisplayName, isChecked = step.IsChecked };
                copiedSteps.Add(await graph.CreateStepAsync(to.Id, copy.Id, stepBody, ct));
            }
        }
        catch (Exception stepFailure)
        {
            throw new McpException(
                $"Move incomplete: the copy was created in '{to.DisplayName}' as task {copy.Id} but its steps failed " +
                $"after {copiedSteps.Count} of {steps.Count}: {stepFailure.Message} The original in '{from.DisplayName}' " +
                $"(task {original.Id}) was kept, so '{original.Title}' is now in both lists.");
        }

        try
        {
            await graph.DeleteTaskAsync(from.Id, original.Id, ct);
        }
        catch (Exception deleteFailure)
        {
            throw new McpException(
                $"Move incomplete: the copy was created in '{to.DisplayName}' as task {copy.Id} with all " +
                $"{steps.Count} steps, but deleting the original in '{from.DisplayName}' (task {original.Id}) " +
                $"failed: {deleteFailure.Message} '{original.Title}' is now in both lists.");
        }

        return TaskViews.ToView(copy, to, clock, copiedSteps) with
        {
            Note = $"Moved from '{from.DisplayName}'; it has a new id in '{to.DisplayName}'.",
        };
    });

    [McpServerTool(Name = "add_step")]
    [Description("Adds a step (checklist item) to a task. Returns the task with all its steps.")]
    public async Task<TaskView> AddStep(
        [Description("The list id the task is in.")] string list_id,
        [Description("The task id.")] string task_id,
        [Description("The step's text.")] string text,
        CancellationToken ct = default) => await Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("text must not be empty.");
        }

        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        await graph.CreateStepAsync(list.Id, task_id, new { displayName = text.Trim() }, ct);
        return await this.ReadWithStepsAsync(list, task_id, ct);
    });

    [McpServerTool(Name = "update_step", Idempotent = true)]
    [Description("Changes a step's text, or ticks it off (done=true) or back on (done=false). Returns the task with all its steps.")]
    public async Task<TaskView> UpdateStep(
        [Description("The list id the task is in.")] string list_id,
        [Description("The task id.")] string task_id,
        [Description("The step id (from get_task).")] string step_id,
        [Description("New text.")] string? text = null,
        [Description("true to tick the step off, false to untick it.")] bool? done = null,
        CancellationToken ct = default) => await Run(async () =>
    {
        Dictionary<string, object> patch = new Dictionary<string, object>();
        if (text is not null)
        {
            patch["displayName"] = text.Trim();
        }

        if (done is { } isChecked)
        {
            patch["isChecked"] = isChecked;
        }

        if (patch.Count == 0)
        {
            throw new ArgumentException("Nothing to change: pass text or done.");
        }

        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        await graph.UpdateStepAsync(list.Id, task_id, step_id, patch, ct);
        return await this.ReadWithStepsAsync(list, task_id, ct);
    });

    [McpServerTool(Name = "delete_step", Destructive = true)]
    [Description("Removes a step from a task. Returns the task with the steps left.")]
    public async Task<TaskView> DeleteStep(
        [Description("The list id the task is in.")] string list_id,
        [Description("The task id.")] string task_id,
        [Description("The step id (from get_task).")] string step_id,
        CancellationToken ct = default) => await Run(async () =>
    {
        GraphTaskList list = await this.ResolveListAsync(list_id, ct);
        await graph.DeleteStepAsync(list.Id, task_id, step_id, ct);
        return await this.ReadWithStepsAsync(list, task_id, ct);
    });

    // ---- helpers ---------------------------------------------------------------------------

    /// <summary>A task as Graph returned it after a due-date check, and what to tell the user about it.</summary>
    private sealed record HeldDue(GraphTask Task, string? Note);

    /// <summary>
    /// To Do can put a repeating task on a different date from the one asked for: on 2026-11-25
    /// "every 2 days from Nov 26" came back due Nov 27, while daily and weekly tasks with the same
    /// date landed on it. The cause is To Do's, not this server's (it sends the same date-only value
    /// as the due date and the range start), so the result is checked rather than trusted: on a
    /// mismatch, the date is set once more and the result says what happened either way. A
    /// response without a due date is not checked.
    /// </summary>
    private async Task<HeldDue> HoldDueAsync(
        GraphTaskList list, GraphTask task, DateOnly wanted, GraphRecurrence recurrence, CancellationToken ct)
    {
        if (clock.ToLocalDate(task.DueDateTime) is not { } got || got == wanted)
        {
            return new HeldDue(task, null);
        }

        logger.LogWarning(
            "To Do put repeating task {TaskId} in list {ListId} on {Got} instead of {Wanted} ({Pattern}); setting it again.",
            task.Id, list.Id, Day(got), Day(wanted), Recurrence.Describe(recurrence));
        GraphTask again = await this.PatchRepeatingAsync(list.Id, task.Id, this.DuePatch(wanted, recurrence), recurrence, ct);
        DateOnly? now = clock.ToLocalDate(again.DueDateTime);
        if (now is null || now == wanted)
        {
            return new HeldDue(again, $"To Do first put this on {Day(got)}; it was set back to {Day(wanted)}.");
        }

        logger.LogWarning(
            "To Do kept repeating task {TaskId} in list {ListId} on {Now} after a second request for {Wanted}.",
            task.Id, list.Id, Day(now.Value), Day(wanted));
        return new HeldDue(again,
            $"Asked for {Day(wanted)}, but To Do keeps this on {Day(now.Value)} for {Recurrence.Describe(recurrence)}. " +
            "Tell the user; they can change the date in the To Do app.");
    }

    /// <summary>
    /// Applies a PATCH that changes the due date or recurrence of a task that already repeats,
    /// without To Do copying the task. Seen against live To Do on 2026-12-01: such a PATCH leaves
    /// the task behind (on its old date, or another one) and adds a repeating copy on the date asked
    /// for, one copy per PATCH. That is how one skip_overdue doubled seven daily tasks. A task that
    /// does not repeat takes a due date and a recurrence in one PATCH and is not copied, so the
    /// recurrence comes off first. If the change is then refused, the recurrence goes back on as it
    /// was, so a failed move never quietly turns a repeating task into a one-off.
    /// </summary>
    private async Task<GraphTask> PatchRepeatingAsync(
        string listId, string taskId, Dictionary<string, object?> patch, GraphRecurrence was, CancellationToken ct)
    {
        await graph.UpdateTaskAsync(listId, taskId, new Dictionary<string, object?> { ["recurrence"] = null }, ct);
        try
        {
            return await graph.UpdateTaskAsync(listId, taskId, patch, ct);
        }
        catch (GraphRequestException refused)
        {
            throw await this.RestoreRecurrenceAsync(listId, taskId, was, refused, ct);
        }
    }

    /// <summary>
    /// Puts a recurrence back after a refused move and returns the exception to throw: the
    /// refusal itself, or one that says the task no longer repeats when the restore is refused too.
    /// </summary>
    private async Task<GraphRequestException> RestoreRecurrenceAsync(
        string listId, string taskId, GraphRecurrence was, GraphRequestException refused, CancellationToken ct)
    {
        try
        {
            await graph.UpdateTaskAsync(listId, taskId, new Dictionary<string, object?> { ["recurrence"] = Recurrence.Normalize(was) }, ct);
            return refused;
        }
        catch (GraphRequestException alsoRefused)
        {
            logger.LogWarning(
                "Task {TaskId} in list {ListId} lost its recurrence: the move was refused ({Refused}) and so was putting it back ({AlsoRefused}).",
                taskId, listId, refused.Message, alsoRefused.Message);
            return new GraphRequestException(refused.Status,
                $"the move was refused, and putting the repeat back was refused too ({alsoRefused.Message}), " +
                "so this task no longer repeats. Tell the user; they can set the repeat again in To Do.");
        }
    }

    /// <summary>A due date and the same date as the recurrence's start, so the pattern counts from it.</summary>
    private Dictionary<string, object?> DuePatch(DateOnly due, GraphRecurrence recurrence)
    {
        GraphRecurrence restarted = Recurrence.Normalize(recurrence);
        restarted.Range.StartDate = Day(due);
        return new Dictionary<string, object?>
        {
            ["dueDateTime"] = clock.DueDate(due),
            ["recurrence"] = restarted,
        };
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string? JoinNotes(string? first, string? second) =>
        first is null ? second : second is null ? first : first + " " + second;

    private async Task<TaskView> ReadWithStepsAsync(GraphTaskList list, string taskId, CancellationToken ct)
    {
        GraphTask task = await graph.GetTaskAsync(list.Id, taskId, ct);
        List<GraphChecklistItem> steps = await graph.GetStepsAsync(list.Id, task.Id, ct);
        return TaskViews.ToView(task, list, clock, steps);
    }

    /// <summary>
    /// The create body for move_task's copy: every field the tool promises to carry, taken as Graph
    /// returned it (todoTask properties: https://learn.microsoft.com/graph/api/resources/todotask?view=graph-rest-1.0).
    /// </summary>
    private static Dictionary<string, object> CopyOf(GraphTask t)
    {
        Dictionary<string, object> body = new Dictionary<string, object>
        {
            ["title"] = t.Title,
            ["importance"] = t.Importance,
            ["status"] = t.Status,
            ["isReminderOn"] = t.IsReminderOn,
        };
        if (t.Body is not null)
        {
            body["body"] = t.Body;
        }

        if (t.DueDateTime is not null)
        {
            body["dueDateTime"] = t.DueDateTime;
        }

        if (t.ReminderDateTime is not null)
        {
            body["reminderDateTime"] = t.ReminderDateTime;
        }

        if (t.Recurrence is not null)
        {
            body["recurrence"] = Recurrence.Normalize(t.Recurrence);
        }

        if (t.Categories is { Count: > 0 })
        {
            body["categories"] = t.Categories;
        }

        return body;
    }

    /// <summary>
    /// "In To Do, there are built-in task lists such as Flagged emails and Tasks which cannot be
    /// renamed or deleted." -- https://learn.microsoft.com/graph/api/resources/todotasklist?view=graph-rest-1.0.
    /// A user's own list has wellknownListName "none".
    /// </summary>
    private static void RefuseBuiltIn(GraphTaskList list, string verb)
    {
        if (list.WellknownListName is not null && list.WellknownListName != "none")
        {
            throw new ArgumentException(
                $"'{list.DisplayName}' is a built-in To Do list ({list.WellknownListName}) and cannot be {verb}.");
        }
    }

    private static void RequireRepeatFor(string? repeat, int repeatEvery, string? repeatOn)
    {
        if (repeat is null && (repeatEvery != 1 || repeatOn is not null))
        {
            throw new ArgumentException($"repeat_every and repeat_on need repeat ({Recurrence.RepeatChoices}).");
        }
    }

    private static string DueTodayNote(DateOnly today) =>
        $"A repeating task needs a due date and none was given, so it is due today ({today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}) and repeats from there.";

    private async Task<GraphTaskList> ResolveListAsync(string? nameOrId, CancellationToken ct)
    {
        List<GraphTaskList> lists = await graph.GetListsAsync(ct);
        if (string.IsNullOrWhiteSpace(nameOrId))
        {
            return lists.FirstOrDefault(l => l.WellknownListName == "defaultList")
                ?? lists.FirstOrDefault()
                ?? throw new McpException("No To Do lists found.");
        }

        return lists.FirstOrDefault(l => l.Id == nameOrId)
            ?? lists.FirstOrDefault(l => string.Equals(l.DisplayName, nameOrId.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException(
                $"No list named '{nameOrId}'. Lists: {string.Join(", ", lists.Select(l => l.DisplayName))}.");
    }

    private static string ParseImportance(string value) => value.Trim().ToLowerInvariant() switch
    {
        "low" or "normal" or "high" => value.Trim().ToLowerInvariant(),
        _ => throw new ArgumentException("importance must be low, normal or high."),
    };

    private static string ParseStatus(string value)
    {
        string[] allowed = ["notStarted", "inProgress", "completed", "waitingOnOthers", "deferred"];
        return allowed.FirstOrDefault(a => a.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"status must be one of {string.Join(", ", allowed)}.");
    }

    /// <summary>Turns expected failures into messages Claude can show the user.</summary>
    private static async Task<T> Run<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (ArgumentException e) { throw new McpException(e.Message); }
        catch (GraphRequestException e) { throw new McpException(e.Message); }
        catch (MicrosoftIdentityWebChallengeUserException e)
        {
            throw new McpException(
                "Couldn't get a Microsoft Graph token for this user. Disconnect and reconnect the connector " +
                $"in Claude to sign in and consent again. ({e.MsalUiRequiredException.ErrorCode})");
        }
    }
}
