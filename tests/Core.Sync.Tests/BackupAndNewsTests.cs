using HandloomFactory.Core.Common;
using HandloomFactory.Core.Factory;
using HandloomFactory.Core.Workflow;

namespace HandloomFactory.Core.Sync.Tests;

public class OwnerBackupTests
{
    private const string Password = "a good password";

    private static OwnerBackup For(Factory f, TestPhone phone) => new(phone.Data, phone.SyncStore, phone.Sync, f.Clock);

    [Fact]
    public async Task After_a_reinstall_the_workers_phones_are_still_linked()
    {
        using var f = await new Factory().SetUpAsync();
        var ramesh = await f.LinkAsync(f.Ramesh);
        await f.Owner.Production.SaveDayAsync(Factory.Today.AddDays(-1), new Dictionary<string, int?> { [f.Ramesh.Id] = 2 });
        await f.Owner.SyncAsync();
        await ramesh.SyncAsync();
        var file = (await For(f, f.Owner).CreateAsync("0.8.0", Password, iterations: 1000)).Value!;
        Assert.True(OwnerBackup.IsBackup(file));
        Assert.False(OwnerBackup.IsBackup((await f.Owner.Data.ExportAsync("0.8.0")).Value!));
        Assert.DoesNotContain("Ramesh", file, StringComparison.Ordinal);

        // The old phone still sends something, then it is gone; Ramesh enters sarees meanwhile.
        await f.Owner.Employees.CreateAsync("Kiran", null, Money.FromRupees(500), new DateOnly(2026, 11, 1));
        await f.Owner.Production.SaveDayAsync(Factory.Today.AddDays(-1), new Dictionary<string, int?> { [f.Ramesh.Id] = 3 });
        await f.Owner.SyncAsync();
        await ramesh.SyncAsync();
        await ramesh.Production.SaveOwnTodayAsync(4);
        await ramesh.SyncAsync();
        f.Clock.Advance(TimeSpan.FromHours(30)); // the relay has forgotten all of it

        var phone = f.NewPhone();
        var content = OwnerBackup.Open(file, Password);
        Assert.True((await For(f, phone).RestoreAsync(content, phone.Data.Preview(content.Data).Value!)).Ok);
        Assert.Equal(PhoneRole.Owner, await phone.Sync.RoleAsync());
        Assert.NotNull(await phone.Accounts.PersonNeedingPinAsync()); // the PIN is not in the backup

        await phone.SyncAsync();  // asks Ramesh's phone, sends it the restored data
        await ramesh.SyncAsync(); // answers
        await phone.SyncAsync();
        Assert.Contains(await phone.EntriesAsync(), e => e.Date == Factory.Today && e.SareeCount == 4);
        Assert.Equal(2, (await ramesh.EntriesAsync()).Single(e => e.Date == Factory.Today.AddDays(-1)).SareeCount);

        // And it goes on as before, both ways.
        await ramesh.Production.SaveOwnTodayAsync(1);
        await ramesh.SyncAsync();
        await phone.SyncAsync();
        Assert.Contains(await phone.EntriesAsync(), e => e.Date == Factory.Today.AddDays(1) && e.SareeCount == 1);
    }

    [Fact]
    public async Task Restoring_on_the_same_phone_keeps_newer_links()
    {
        using var f = await new Factory().SetUpAsync();
        await f.LinkAsync(f.Ramesh);
        var backup = For(f, f.Owner);
        var content = OwnerBackup.Open((await backup.CreateAsync("0.8.0", Password, iterations: 1000)).Value!, Password);
        await f.LinkAsync(f.Ramesh); // another phone since
        var now = (await f.Owner.Sync.ChannelAsync(f.Ramesh.Id))!;

        Assert.True((await backup.RestoreAsync(content, f.Owner.Data.Preview(content.Data).Value!)).Ok);

        Assert.Equal(now.Topic, (await f.Owner.Sync.ChannelAsync(f.Ramesh.Id))!.Topic);
    }

    [Fact]
    public async Task Only_the_owner_can_make_one_and_only_the_password_opens_it()
    {
        using var f = await new Factory().SetUpAsync();
        var ramesh = await f.LinkAsync(f.Ramesh);
        await ramesh.Accounts.LoginAsync(f.Ramesh.Id, "1111");
        Assert.Equal(ErrorCode.NotAllowed, (await For(f, ramesh).CreateAsync("0.8.0", Password, iterations: 1000)).Error!.Code);

        var file = (await For(f, f.Owner).CreateAsync("0.8.0", Password, iterations: 1000)).Value!;
        Assert.Throws<WrongBackupPasswordException>(() => OwnerBackup.Open(file, "another password"));
        Assert.Throws<InvalidDataException>(() => OwnerBackup.Open("{}", Password));
        Assert.Throws<InvalidDataException>(() => OwnerBackup.Open(file[..^40], Password));
        await Assert.ThrowsAsync<ArgumentException>(() => For(f, f.Owner).CreateAsync("0.8.0", "short"));
    }
}

public class NewsTests
{
    [Fact]
    public async Task The_owner_hears_about_submitted_sarees_once()
    {
        using var f = await new Factory().SetUpAsync();
        var ramesh = await f.LinkAsync(f.Ramesh);
        await ramesh.Production.SaveOwnTodayAsync(3);
        await ramesh.SyncAsync();

        var news = Assert.Single((await f.Owner.SyncAsync()).News);
        Assert.Equal((SyncNewsKind.Submitted, "Ramesh", 3, Factory.Today), (news.Kind, news.Name, news.Count, news.Days.Start));
        Assert.Equal(3, (await f.Owner.EntriesAsync()).Single().SareeCount); // already stored when it is told
        Assert.Empty((await f.Owner.SyncAsync()).News);

        // The worker's phone sends its entries again after the owner's was away: no news.
        f.Clock.Advance(TimeSpan.FromHours(13));
        await f.Owner.SyncAsync();
        await ramesh.SyncAsync();
        Assert.Empty((await f.Owner.SyncAsync()).News);

        // With the ntfy app in use, the owner hears it from there.
        await f.Owner.Sync.SetNotificationsAsync(true);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        await ramesh.Production.SaveOwnTodayAsync(5);
        await ramesh.SyncAsync();
        Assert.Empty((await f.Owner.SyncAsync()).News);
    }

    [Fact]
    public async Task A_worker_hears_about_corrections_and_payments_but_not_when_linking()
    {
        using var f = await new Factory().SetUpAsync();
        await f.Owner.Production.SaveDayAsync(Factory.Today, new Dictionary<string, int?> { [f.Ramesh.Id] = 2 });
        var phone = f.NewPhone();
        await phone.Sync.JoinAsync((await f.Owner.Sync.CreateInviteAsync(f.Ramesh.Id, Factory.Relay)).ToText());
        await f.Owner.SyncAsync();
        Assert.Empty((await phone.SyncAsync()).News);

        await f.Owner.Production.SaveDayAsync(Factory.Today, new Dictionary<string, int?> { [f.Ramesh.Id] = 6 });
        await f.Owner.SyncAsync();
        var set = Assert.Single((await phone.SyncAsync()).News);
        Assert.Equal((SyncNewsKind.SetByOwner, 6), (set.Kind, set.Count));

        f.Clock.Set(new DateTimeOffset(2026, 11, 28, 19, 0, 0, TimeSpan.FromHours(5.5)));
        Assert.True((await f.Owner.Payments.MarkPaidAsync(f.Ramesh.Id, Periods.PayWeek(Factory.Today).Start, new DateOnly(2026, 11, 28))).Ok);
        await f.Owner.SyncAsync();
        var paid = Assert.Single((await phone.SyncAsync()).News);
        Assert.Equal((SyncNewsKind.Paid, Money.FromRupees(3000)), (paid.Kind, paid.Amount));
        Assert.Empty((await phone.SyncAsync()).News);
    }

    [Fact]
    public async Task Weekly_wages_are_told_by_the_app_itself_when_ntfy_is_off()
    {
        using var f = await new Factory().SetUpAsync();
        await f.Owner.Production.SaveDayAsync(Factory.Today, new Dictionary<string, int?> { [f.Ramesh.Id] = 2, [f.Suma.Id] = 1 });
        await f.Owner.SyncAsync();
        Assert.Null(await f.Owner.Sync.TakeWeeklyNewsIfDueAsync()); // Monday
        f.Clock.Set(new DateTimeOffset(2026, 11, 28, 18, 30, 0, TimeSpan.FromHours(5.5)));
        Assert.False(await f.Owner.Sync.SendWeeklyNoticeIfDueAsync());
        var news = (await f.Owner.Sync.TakeWeeklyNewsIfDueAsync())!;
        Assert.Equal((2, Money.FromRupees(1450)), (news.Count, news.Amount));
        Assert.Null(await f.Owner.Sync.TakeWeeklyNewsIfDueAsync()); // once
        Assert.Empty(f.Relay1.Notifications);
    }
}
