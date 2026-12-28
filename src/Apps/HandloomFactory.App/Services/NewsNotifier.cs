using Android.App;
using Android.Content;
using AndroidX.Core.App;
using HandloomFactory.App.Resources.Strings;
using HandloomFactory.Core.Sync;
using AndroidApp = Android.App.Application;

namespace HandloomFactory.App.Services;

/// <summary>
/// Android notifications for what a sync brought (TD-08): the owner hears that a worker submitted sarees and that the
/// weekly wages are ready; a worker hears about payments and corrections. On a locked screen only "there is news" shows.
/// </summary>
public static class NewsNotifier
{
    private const string ChannelId = "news";

    public static void Show(SyncNews news)
    {
        var context = AndroidApp.Context;
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
            manager.CreateNotificationChannel(new NotificationChannel(ChannelId, AppResources.News_Channel, NotificationImportance.Default));
        }

        var open = context.PackageManager!.GetLaunchIntentForPackage(context.PackageName!)!;
        open.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
        var pending = PendingIntent.GetActivity(context, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        NotificationCompat.Builder New(string text) => new NotificationCompat.Builder(context, ChannelId)
            .SetSmallIcon(Resource.Drawable.notification_icon)!
            .SetContentTitle(AppInfo.Current.Name)!
            .SetContentText(text)!
            .SetStyle(new NotificationCompat.BigTextStyle().BigText(text))!
            .SetContentIntent(pending)!
            .SetAutoCancel(true)!;

        var notification = New(Text(news))
            .SetVisibility(NotificationCompat.VisibilityPrivate)!
            .SetPublicVersion(New(AppResources.News_Hidden).Build())!
            .Build()!;
        try
        {
            NotificationManagerCompat.From(context)!.Notify(news.Key, 7201, notification);
        }
        catch (Java.Lang.SecurityException)
        {
            // Notifications not allowed: the numbers are on the screen when the app is opened.
        }
    }

    private static string Text(SyncNews news) => news.Kind switch
    {
        SyncNewsKind.Submitted when news.Days.Start == DateOnly.FromDateTime(DateTime.Now) => Services.Show.Format(AppResources.Notify_Submitted, news.Name, news.Count),
        SyncNewsKind.Submitted => Services.Show.Format(AppResources.News_SubmittedOn, news.Name, news.Count, Services.Show.Day(news.Days.Start)),
        SyncNewsKind.WeeklyReady => Services.Show.Format(AppResources.Notify_Weekly, news.Amount, news.Count),
        SyncNewsKind.Paid => Services.Show.Format(AppResources.News_Paid, news.Amount, Services.Show.Range(news.Days)),
        _ => Services.Show.Format(AppResources.News_SetByOwner, Services.Show.Day(news.Days.Start), news.Count),
    };
}
