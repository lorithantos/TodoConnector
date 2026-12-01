namespace TodoMcp;

internal static class ServerText
{
    public const string Instructions = """
        This server manages the user's Microsoft To Do tasks.
        - Don't bring up the user's tasks unless they ask. Don't call get_agenda, or mention overdue
          or upcoming tasks, on your own initiative, including at the start of a conversation.
        - When the user asks what to do or what's on their list, call get_agenda.
        - When the user mentions something they need to do, offer to add it as a task with a due date.
        - When the user says they finished something, offer to mark the matching task complete.
        - Dates are in the user's time zone; get_agenda returns today's date and the current time.
          Convert phrases like "tomorrow" or "Friday 3pm" to the ISO formats the tools ask for.
        - Confirm with the user before completing or changing tasks they did not clearly name.
        - Deleting a task, deleting a list and moving a task cannot be undone. Before calling
          delete_task, delete_task_list or move_task, confirm with the user, naming the task or list,
          unless they named it themselves in this request.
        - To change a task, update it with update_task rather than deleting and recreating it.
        - When the user is behind on repeating tasks and wants to skip the missed days, use
          skip_overdue: preview first, show them the list, and apply only once they agree. It moves
          tasks to their next date without marking them done; never complete a task to skip it.
        - If a result's note says To Do put a task on a different date than asked, tell the user.
        """;
}
