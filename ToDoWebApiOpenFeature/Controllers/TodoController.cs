using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using OpenFeature;
using OpenFeature.Model;

namespace ToDoWebApiOpenFeature.Controllers;

[ApiController]
[Route("/todo/{user}")]
public class TodoController : ControllerBase
{
    private readonly ITodoServiceRepository _todos;
    private readonly IFeatureClient _features;

    public TodoController(ITodoServiceRepository todos, IFeatureClient features)
    {
        _todos = todos;
        _features = features;
    }

    [HttpGet]
    public Task<List<Todo>> List(string user) => Process(user, _todos.UsersTodos(user));

    [HttpPost]
    public async Task<IActionResult> Add(string user, Todo todo)
    {
        todo.Id ??= Guid.NewGuid().ToString();
        return StatusCode(201, await Process(user, _todos.Update(user, list => list.Add(todo))));
    }

    [HttpDelete]
    public IActionResult RemoveAll(string user)
    {
        _todos.Update(user, list => list.Clear());
        return NoContent();
    }

    [HttpDelete("{id}")]
    public Task<List<Todo>> Remove(string user, string id) =>
        Process(user, _todos.Update(user, list => list.RemoveAll(t => t.Id == id)));

    [HttpPut("{id}/resolve")]
    public Task<List<Todo>> Resolve(string user, string id) => Process(user, _todos.Update(user, list =>
    {
        foreach (var todo in list.Where(t => t.Id == id)) todo.Resolved = true;
    }));

    private async Task<List<Todo>> Process(string user, IReadOnlyList<Todo> todos)
    {
        var context = EvaluationContext.Builder().SetTargetingKey(user).Build();
        var processed = new List<Todo>();
        foreach (var todo in todos)
        {
            processed.Add(new Todo
            {
                Id = todo.Id, Title = await ProcessTitle(todo.Title, context), Resolved = todo.Resolved, When = todo.When
            });
        }

        return processed;
    }

    // a feature that is not set gives the default, which is chosen here to be something no feature can be
    private async Task<string> ProcessTitle(string title, EvaluationContext context)
    {
        switch (title)
        {
            case null:
                return null!;
            case "buy":
                var text = await _features.GetStringValueAsync("FEATURE_STRING", null!, context);
                if (text != null) title += " " + text;
                break;
            case "pay":
                var number = await _features.GetDoubleValueAsync("FEATURE_NUMBER", double.NaN, context);
                if (!double.IsNaN(number)) title += " " + number.ToString(CultureInfo.InvariantCulture);
                break;
            case "find":
                var json = await _features.GetObjectValueAsync("FEATURE_JSON", new Value(), context);
                if (json.IsStructure && json.AsStructure!.TryGetValue("foo", out var foo)) title += " " + foo!.AsString;
                break;
        }

        return await _features.GetBooleanValueAsync("FEATURE_TITLE_TO_UPPERCASE", false, context)
            ? title.ToUpperInvariant()
            : title;
    }
}
