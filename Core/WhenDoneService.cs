using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VideoTools.Core;

public enum QueueWhenDoneAction
{
    DoNothing,
    Shutdown,
    Sleep,
    Hibernate,
    Lock,
    LogOff,
    QuitApp
}

public sealed record QueueWhenDoneOption(
    QueueWhenDoneAction Action,
    string Label,
    string CountdownVerb,
    int CountdownSeconds,
    string Description)
{
    public override string ToString() => Label;
}

public sealed record WhenDoneExecutionResult(
    bool Success,
    bool DispatchedSystemShutdown,
    string Message);

public static class WhenDoneService
{
    public static IReadOnlyList<QueueWhenDoneOption> Options { get; } =
    [
        new(
            QueueWhenDoneAction.DoNothing,
            "Hiçbir şey yapma",
            string.Empty,
            0,
            "Kuyruk bittiğinde ek sistem eylemi uygulanmaz."),
        new(
            QueueWhenDoneAction.Shutdown,
            "Bilgisayarı Kapat",
            "bilgisayar kapatılacak",
            30,
            "Kuyruk tamamlandıktan sonra 30 saniyelik iptal edilebilir sayaçla bilgisayarı kapatır."),
        new(
            QueueWhenDoneAction.Sleep,
            "Uyku",
            "bilgisayar uyku moduna geçecek",
            15,
            "Kuyruk tamamlandıktan sonra 15 saniyelik sayaçla bilgisayarı uyku moduna alır."),
        new(
            QueueWhenDoneAction.Hibernate,
            "Hazırda Beklet",
            "bilgisayar hazırda bekletilecek",
            15,
            "Kuyruk tamamlandıktan sonra 15 saniyelik sayaçla sistemi hazırda bekletir (Hibernate)."),
        new(
            QueueWhenDoneAction.Lock,
            "Kilitle",
            "oturum kilitlenecek",
            10,
            "Kuyruk tamamlandıktan sonra 10 saniyelik sayaçla Windows oturumunu kilitler."),
        new(
            QueueWhenDoneAction.LogOff,
            "Oturumu Kapat",
            "Windows oturumu kapatılacak",
            15,
            "Kuyruk tamamlandıktan sonra 15 saniyelik sayaçla aktif Windows oturumunu kapatır."),
        new(
            QueueWhenDoneAction.QuitApp,
            "Uygulamayı Kapat",
            "VideoTools Studio kapatılacak",
            10,
            "Kuyruk tamamlandıktan sonra 10 saniyelik sayaçla uygulamadan çıkar.")
    ];

    public static QueueWhenDoneOption GetOption(QueueWhenDoneAction action)
        => Options.FirstOrDefault(o => o.Action == action) ?? Options[0];

    public static WhenDoneExecutionResult Execute(QueueWhenDoneAction action, Action? requestQuitApp)
    {
        try
        {
            switch (action)
            {
                case QueueWhenDoneAction.DoNothing:
                    return new WhenDoneExecutionResult(true, false, "Ek işlem uygulanmadı.");

                case QueueWhenDoneAction.Shutdown:
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "shutdown",
                        Arguments = "/s /t 5 /c \"VideoTools Studio toplu kuyruk islemleri tamamlandi.\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    return new WhenDoneExecutionResult(true, true, "Bilgisayar kapatma komutu gönderildi.");

                case QueueWhenDoneAction.Sleep:
                    bool sleepOk = SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
                    return sleepOk
                        ? new WhenDoneExecutionResult(true, false, "Bilgisayar uyku moduna alındı.")
                        : new WhenDoneExecutionResult(false, false, "Uyku modu başlatılamadı (sistem desteklemiyor olabilir).");

                case QueueWhenDoneAction.Hibernate:
                    bool hibernateOk = SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false);
                    if (!hibernateOk)
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "shutdown",
                            Arguments = "/h",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                    }
                    return new WhenDoneExecutionResult(true, false, "Hazırda bekletme komutu gönderildi.");

                case QueueWhenDoneAction.Lock:
                    bool lockOk = LockWorkStation();
                    return lockOk
                        ? new WhenDoneExecutionResult(true, false, "Windows oturumu kilitlendi.")
                        : new WhenDoneExecutionResult(false, false, "Oturum kilitlenemedi.");

                case QueueWhenDoneAction.LogOff:
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "shutdown",
                        Arguments = "/l",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    return new WhenDoneExecutionResult(true, false, "Oturumu kapatma komutu gönderildi.");

                case QueueWhenDoneAction.QuitApp:
                    if (requestQuitApp is null)
                        return new WhenDoneExecutionResult(false, false, "Uygulama kapatma geri çağrısı tanımlı değil.");
                    requestQuitApp();
                    return new WhenDoneExecutionResult(true, false, "Uygulama kapatılıyor.");

                default:
                    return new WhenDoneExecutionResult(true, false, "Ek işlem uygulanmadı.");
            }
        }
        catch (Exception ex)
        {
            return new WhenDoneExecutionResult(false, false, ex.Message);
        }
    }

    public static bool TryAbortSystemShutdown()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "shutdown",
                Arguments = "/a",
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("PowrProf.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
