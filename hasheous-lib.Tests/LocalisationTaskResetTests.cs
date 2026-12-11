using System.Linq.Expressions;
using System.Reflection;
using hasheous_server.Classes;
using hasheous_server.Models.Tasks;

namespace hasheous_lib.Tests;

public class LocalisationTaskResetTests
{
    [Fact]
    public void LocalisationTaskPredicateTranslatesWithoutAccessingParameters()
    {
        var field = typeof(Localisation).GetField("LocalisationTaskPredicate", BindingFlags.NonPublic | BindingFlags.Static)!;
        var predicate = Assert.IsType<Expression<Func<QueueItemModel, bool>>>(field.GetValue(null), exactMatch: false);

        var (sql, parameters) = TaskQueryTranslator.Translate(predicate);

        Assert.Contains("`task_name`", sql);
        Assert.DoesNotContain("parameters", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains((int)TaskType.AILocalisationGeneration, parameters.Values);
        Assert.Contains((int)TaskType.AILocalisationGenerationRegional, parameters.Values);
    }

    [Theory]
    [InlineData("fr", new[] { "fr-FR", "FR-ca" })]
    [InlineData("fr-FR", new string[0])]
    [InlineData("en", new[] { "fr", "fr-FR", "FR-ca", "french-CA", "de-DE" })]
    public void SelectsTasksForChangedLocale(string locale, string[] expectedLanguages)
    {
        var tasks = new[]
        {
            TaskForLanguage("fr"), TaskForLanguage("fr-FR"), TaskForLanguage("FR-ca"),
            TaskForLanguage("french-CA"), TaskForLanguage("de-DE"),
            new QueueItemModel(), new QueueItemModel { Parameters = new Dictionary<string, string>() }
        };
        var method = typeof(Localisation).GetMethod("SelectLocalisationTasksToReset", BindingFlags.NonPublic | BindingFlags.Static)!;

        var selected = Assert.IsAssignableFrom<IEnumerable<QueueItemModel>>(method.Invoke(null, new object[] { locale, tasks }));
        var selectedTasks = selected.ToList();

        Assert.Equal(expectedLanguages, selectedTasks.Where(t => t.Parameters?.ContainsKey("language") == true)
            .Select(t => t.Parameters!["language"]));
        Assert.Equal(locale == "en" ? tasks.Length : expectedLanguages.Length, selectedTasks.Count);
    }

    [Fact]
    public void UnsupportedTaskPropertyProducesHelpfulError()
    {
        var error = Assert.Throws<NotSupportedException>(() =>
            TaskQueryTranslator.Translate(task => task.Parameters != null));

        Assert.Contains("Parameters", error.Message);
    }

    [Fact]
    public void UnsupportedTaskExpressionInsideMethodArgumentProducesHelpfulError()
    {
        var error = Assert.Throws<NotSupportedException>(() =>
            TaskQueryTranslator.Translate(task => task.Result!.Contains(task.Parameters!["language"])));

        Assert.Contains("Parameters", error.Message);
    }

    [Fact]
    public void CapturedValuesRemainSupported()
    {
        long id = 42;
        var (sql, parameters) = TaskQueryTranslator.Translate(task => task.DataObjectId == id);

        Assert.Contains("`dataobjectid`", sql);
        Assert.Contains(id, parameters.Values);
    }

    private static QueueItemModel TaskForLanguage(string language) =>
        new QueueItemModel { Parameters = new Dictionary<string, string> { ["language"] = language } };
}
