namespace AntarusPoFinder.Core.Services;

/// <summary>Решение при уходе из редактора. Результат сохранения должен дойти до вызывающего окна:
/// иначе ответ «Да» в вопросе об уходе превращается в «Отмена» и новая ревизия не записывается.</summary>
public static class ParamTableEditorExit
{
    public enum Choice { Save, Discard, Cancel }
    public enum Outcome { Saved, Discarded, Stay }

    public static Outcome Resolve(bool hasChanges, Func<Choice> ask, Func<bool> save)
    {
        if (!hasChanges) return Outcome.Discarded;
        return ask() switch
        {
            Choice.Save => save() ? Outcome.Saved : Outcome.Stay,
            Choice.Discard => Outcome.Discarded,
            _ => Outcome.Stay,
        };
    }
}
