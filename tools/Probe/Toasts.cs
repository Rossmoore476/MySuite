using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Probe;

internal static class Toasts
{
    public static void ShowReply()
    {
        var toast = new AppNotificationBuilder()
            .AddArgument("action", "open")
            .AddText("MySuite Probe")
            .AddText("Type a reply and press Send.")
            .AddTextBox("reply", "Reply", "")
            .AddButton(new AppNotificationButton("Send").AddArgument("action", "reply").SetInputId("reply"))
            .BuildNotification();
        AppNotificationManager.Default.Show(toast);
        Log.Write($"reply toast shown: id {toast.Id}, setting {AppNotificationManager.Default.Setting}");
    }

    public static void Schedule(TimeSpan delay)
    {
        var xml = new XmlDocument();
        xml.LoadXml("""
            <toast launch="action=scheduled"><visual><binding template="ToastGeneric">
              <text>MySuite Probe</text><text>This was scheduled earlier. Click it.</text>
            </binding></visual></toast>
            """);
        var due = DateTimeOffset.Now + delay;
        ToastNotificationManager.CreateToastNotifier().AddToSchedule(new ScheduledToastNotification(xml, due));
        Log.Write($"toast scheduled for {due:HH:mm:ss}");
    }
}
