namespace ProcessYard.App.Actions.Services;

internal static class DefinitionEditorActions
{
    public static async Task SaveAsync(Func<Task> save, Action<bool> setSaving)
    {
        setSaving(true);
        try
        {
            await save();
        }
        finally
        {
            setSaving(false);
        }
    }
}