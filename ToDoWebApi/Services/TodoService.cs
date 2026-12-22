public interface ITodoServiceRepository
{
    IReadOnlyList<Todo> UsersTodos(string user);

    /// <summary>
    /// Changes a user's todos, one change at a time, and returns them.
    /// </summary>
    IReadOnlyList<Todo> Update(string user, Action<List<Todo>> change);
}

public class TodoServiceInMemoryRepository : ITodoServiceRepository
{
    private readonly Dictionary<string, List<Todo>> _todos = new();

    public IReadOnlyList<Todo> UsersTodos(string user) => Update(user, _ => { });

    public IReadOnlyList<Todo> Update(string user, Action<List<Todo>> change)
    {
        lock (_todos)
        {
            if (!_todos.TryGetValue(user, out var todos)) _todos[user] = todos = new List<Todo>();
            change(todos);
            return todos.ToList();
        }
    }
}
