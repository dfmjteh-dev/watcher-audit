namespace Watcher.Capture;

// Выполняется только одна ветка. Выход из неё освобождает ресурсы до смены режима.
internal static class CaptureRouter
{
    internal static Task RunAsync(string mode, Func<Task> video, Func<Task> activity) => mode switch
    {
        "video" => video(),
        "activity" => activity(),
        _ => throw new InvalidDataException("unsupported capture mode"),
    };
}
