using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Exceptions;

namespace Conversia.Domain.UnitTests.Entities;

public class ContactAutomatedSenderTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Contact_Starts_With_No_AutomatedSender_Verdict()
    {
        var contact = Contact.Create(Tenant, "573001234567", "Laura", T0);

        Assert.Equal(AutomatedSenderVerdict.None, contact.AutomatedSender);
        Assert.Null(contact.AutomatedSenderReason);
        Assert.Null(contact.AutomatedSenderAt);
        Assert.False(contact.IsAutomatedSender);
    }

    [Fact]
    public void FlagAutomatedSender_Transitions_From_None_To_Detected_And_Normalizes_Utc()
    {
        var contact = Contact.Create(Tenant, "573001234567", null, T0);
        var localTime = new DateTime(2026, 11, 30, 13, 0, 0, DateTimeKind.Local);

        var changed = contact.FlagAutomatedSender("auto_reply_phrase", localTime);

        Assert.True(changed);
        Assert.Equal(AutomatedSenderVerdict.Detected, contact.AutomatedSender);
        Assert.Equal("auto_reply_phrase", contact.AutomatedSenderReason);
        Assert.Equal(localTime.ToUniversalTime(), contact.AutomatedSenderAt);
        Assert.Equal(DateTimeKind.Utc, contact.AutomatedSenderAt!.Value.Kind);
        Assert.True(contact.IsAutomatedSender);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("AutoReply")]
    [InlineData("1reason")]
    [InlineData("bad-reason")]
    [InlineData("this_reason_is_definitely_longer_than_forty_chars")]
    public void FlagAutomatedSender_Rejects_Invalid_Reason(string reason)
    {
        var contact = Contact.Create(Tenant, "573001234567", null, T0);

        Assert.Throws<DomainException>(() => contact.FlagAutomatedSender(reason, T0));
    }

    [Fact]
    public void FlagAutomatedSender_Does_Not_Override_Detected_Confirmed_Or_Dismissed()
    {
        var detected = Contact.Create(Tenant, "573001234567", null, T0);
        Assert.True(detected.FlagAutomatedSender("auto_reply_phrase", T0));
        Assert.False(detected.FlagAutomatedSender("fast_replies", T0.AddMinutes(1)));
        Assert.Equal("auto_reply_phrase", detected.AutomatedSenderReason);

        var confirmed = Contact.Create(Tenant, "573001234568", null, T0);
        confirmed.MarkAutomatedSender(T0);
        Assert.False(confirmed.FlagAutomatedSender("auto_reply_phrase", T0.AddMinutes(1)));
        Assert.Equal(AutomatedSenderVerdict.Confirmed, confirmed.AutomatedSender);
        Assert.Equal("marked_by_user", confirmed.AutomatedSenderReason);

        var dismissed = Contact.Create(Tenant, "573001234569", null, T0);
        dismissed.DismissAutomatedSender(T0);
        Assert.False(dismissed.FlagAutomatedSender("auto_reply_phrase", T0.AddMinutes(1)));
        Assert.Equal(AutomatedSenderVerdict.Dismissed, dismissed.AutomatedSender);
        Assert.Null(dismissed.AutomatedSenderReason);
        Assert.False(dismissed.IsAutomatedSender);
    }

    [Fact]
    public void MarkAutomatedSender_Sets_Confirmed_From_Any_State()
    {
        var contact = Contact.Create(Tenant, "573001234567", null, T0);
        contact.DismissAutomatedSender(T0);

        contact.MarkAutomatedSender(T0.AddMinutes(5));

        Assert.Equal(AutomatedSenderVerdict.Confirmed, contact.AutomatedSender);
        Assert.Equal("marked_by_user", contact.AutomatedSenderReason);
        Assert.Equal(T0.AddMinutes(5), contact.AutomatedSenderAt);
        Assert.True(contact.IsAutomatedSender);
    }

    [Fact]
    public void DismissAutomatedSender_Sets_Dismissed_And_Clears_Reason()
    {
        var contact = Contact.Create(Tenant, "573001234567", null, T0);
        contact.FlagAutomatedSender("repeated_text", T0);

        contact.DismissAutomatedSender(T0.AddMinutes(5));

        Assert.Equal(AutomatedSenderVerdict.Dismissed, contact.AutomatedSender);
        Assert.Null(contact.AutomatedSenderReason);
        Assert.Equal(T0.AddMinutes(5), contact.AutomatedSenderAt);
        Assert.False(contact.IsAutomatedSender);
    }
}
