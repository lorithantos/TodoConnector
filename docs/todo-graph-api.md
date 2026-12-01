# Writing code against the Microsoft To Do API

How the To Do API in Microsoft Graph actually behaves, and the rules this connector follows
because of it. Microsoft's pages ([To Do API overview](https://learn.microsoft.com/graph/todo-concept-overview),
[Update todoTask](https://learn.microsoft.com/graph/api/todotask-update?view=graph-rest-1.0),
[todoTask](https://learn.microsoft.com/graph/api/resources/todotask?view=graph-rest-1.0)) describe the
request shapes and say nothing about most of what is below. Each entry says whether it is
**documented** or **observed**, and observed entries give the date and what was run.

The To Do API is not the Outlook tasks API (`outlookTask`, `Update-MgUserOutlookTask...`). Their docs
turn up in the same searches, and they describe a different, deprecated surface.

## Rules

1. **Never PATCH the due date of a task that already repeats.** Take the recurrence off first, then
   send the due date and the recurrence together. In code: `PatchRepeatingAsync` in
   `src/TodoMcp/Tools/TodoTools.cs`; every schedule change on a repeating task goes through it.
2. **Send a due date and a recurrence in the same PATCH**, with the recurrence's
   `range.startDate` equal to the due date, so the pattern counts from it (`DuePatch`).
3. **Check the due date Graph returns for a repeating task; do not trust it to be the one you
   sent.** Correct it at most once, and say in the result what happened either way (`HoldDueAsync`).
4. **Never complete a repeating task to skip it.** Completing creates the next occurrence and
   records the missed one as done. Move it instead (`skip_overdue`).
5. **Due dates are dates.** Send midnight local in the user's zone, with a Windows zone id; read
   them back by converting to the user's zone and taking the date (`TodoClock`).
6. **Task ids are not stable across a repeating task's life.** Each completion makes a new task
   with a new id. Never cache an id past the call that read it.
7. **Anything destructive is copy-then-delete, and the delete happens last.** There is no move
   endpoint; `move_task` creates the copy and its steps first and deletes the original only once
   the copy is complete.

## Repeating tasks

### Changing the due date of a repeating task forks it (observed, 2026-12-01)

A PATCH that changes `dueDateTime` on a task that already has a `recurrence` does not move the
task. To Do leaves the original behind (on its old date, or on a date of its own choosing) and adds
a new repeating task on the date asked for. One copy per PATCH.

Run in a scratch list against live To Do:

| Request | Result |
|---|---|
| `skip_overdue` on a daily task due 11-28 (one PATCH of due date + recurrence, then the hold's second PATCH) | three open copies, all due 12-01 |
| `update_task` with only `due_date` (body: `dueDateTime` alone) on a daily task due 12-05 | original unchanged on 12-05, new copy on 12-03 |
| PATCH `{"recurrence": null}` on a repeating task | no copy |
| PATCH `dueDateTime` on a task that does not repeat | no copy |
| PATCH `dueDateTime` + `recurrence` on a task that does not repeat (daily) | no copy, landed on the date asked for |

So the trigger is a date change on a task that repeats *at the time of the request*, not the
`recurrence` in the body. The same fork had doubled seven of the user's daily tasks on 2026-11-29,
from one `skip_overdue`. The fix is rule 1, shipped in `0b23795`; afterwards a create, a skip and a
date change on one task left exactly one task.

If the second PATCH is refused after the recurrence came off, `PatchRepeatingAsync` puts the
recurrence back, and if that is refused too the result says the task no longer repeats.

### Every-N-days patterns land on To Do's own alignment (observed)

A daily pattern with an interval above 1 can come back a day off from the date asked for, and a
second request does not move it:

- 2026-11-25: every 2 days from 11-26 came back due 11-27.
- 2026-12-01: every 2 days from 12-03 came back due 12-04, and stayed there after the hold
  cleared the recurrence and set it again.

Daily (interval 1) and weekly patterns created with the same dates landed where asked. The cause
is not known; it looks like To Do aligning the series to something of its own. The code reports the
date that stuck and tells Claude to tell the user, who can change it in the To Do app.

### Setting only a recurrence can shift the due date (observed once)

On 2026-12-01 a PATCH carrying only `recurrence` (start 12-07) on a task due 12-07 came back due
12-06. Sending `dueDateTime` in the same PATCH (rule 2) landed on the date asked for. Prefer that.

### Completing a repeating task makes a new task (observed)

Completed occurrences of the user's daily tasks each carry their own id, and the open occurrence
has another. Completion is how To Do advances a series, which is why rule 4 exists and why ids are
not stable (rule 6).

## Dates and times

- `dueDateTime` is a `dateTimeTimeZone`, but To Do keeps only the date (**documented by example**:
  the update page sends `16:00 Eastern Standard Time` and gets back `04:00 UTC`, midnight Eastern).
- Graph returns due dates in UTC: a Los Angeles midnight in November comes back as
  `T08:00:00.0000000` with `"timeZone": "UTC"`. Convert to the user's zone before taking the date.
- Send zones as Windows ids (`Pacific Standard Time`), which is what Graph documents.
  `TodoClock.GraphZoneId` converts the configured IANA id.
- Reminders are real times and keep their time of day.

## Bodies (notes)

The update page says only HTML is supported for `body` (**documented**). `update_task` currently
sends `contentType: text`; that is an open thread item, not a settled choice.

## Lists

- The built-in lists are marked by `wellknownListName`: `defaultList` (Tasks) and `flaggedEmails`.
  The connector refuses to rename or delete them.
- Deleting a list deletes its tasks with it.

## Finding out how To Do behaves

The docs will not tell you, so test against live To Do, in a scratch list, never in the user's own
lists, and with the user's agreement:

1. Create a list such as "Connector test" and a task shaped like the case in question.
2. Run the one call being tested.
3. Count with `list_tasks` (with `include_completed` when completion is involved) and compare ids
   and dates with what was there before. A response describes one task; only a listing shows a
   copy the call made beside it.
4. Change one thing per run, so a difference has one cause.
5. Delete the list.

Record what you find here, with the date and the requests, and pin it with a test against the fake
Graph in `tests/TodoMcp.Tests` that fails when the rule is broken.
