// Test fixtures only; this runner never dials or sends messages.
using Sefirah.Utils;

var failures = 0;
var total = 0;
void Check(string name, bool passed)
{
    total++;
    Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");
    if (!passed) failures++;
}
var tel = ExternalLinkParser.Parse("TEL:+1 (202) 555 0123");
Check("tel normalizes valid target", tel is { IsSms: false, Body: null } && tel.Numbers.SequenceEqual(["+12025550123"]));
var sms = ExternalLinkParser.Parse("sms:+12025550123,+12025550125?body=Ahoj%20%C5%A0t%C4%9Bp%C3%A1ne%2B");
Check("sms recipients and UTF8 body", sms is { IsSms: true, Body: "Ahoj Štěpáne+" } && sms.Numbers.SequenceEqual(["+12025550123", "+12025550125"]));
Check("unsupported scheme rejected", ExternalLinkParser.Parse("https://example.com") is null);
Check("sefirah package routes to mirroring", ExternalLinkParser.IsMirroringUri(new Uri("sefirah://org.example.app")));
Check("invalid tel never mirrors", !ExternalLinkParser.IsMirroringUri(new Uri("tel://123")));
Check("invalid sms never mirrors", !ExternalLinkParser.IsMirroringUri(new Uri("sms://123")));
Check("empty link rejected", ExternalLinkParser.Parse("tel:") is null);
Check("empty input rejected", ExternalLinkParser.Parse(null) is null);
Check("duplicates removed", ExternalLinkParser.Parse("sms:123,123")?.Numbers.SequenceEqual(["123"]) == true);
Check("literal plus preserved in body", ExternalLinkParser.Parse("sms:123?body=a+b")?.Body == "a+b");
Check("SMS body-only draft remains valid", ExternalLinkParser.Parse("sms:?body=Ahoj%20%C5%A0t%C4%9Bp%C3%A1ne") is { IsSms: true, Body: "Ahoj Štěpáne" });
foreach (var badSms in new[] { "sms:abc123?body=Hi", "sms:123,abc456", "sms:123;ext=9", "sms:123%ZZ", "sms:123,,456" })
    Check("invalid recipient " + badSms, ExternalLinkParser.Parse(badSms) is null);
foreach (var badSms in new[] { "sms://123", "sms:////123", "sms:%2F123" })
    Check("reject slash-shaped " + badSms, ExternalLinkParser.Parse(badSms) is null);
Check("malformed body retained", ExternalLinkParser.Parse("sms:123?body=%ZZ")?.Body == "%ZZ");
Check("tel multiple rejected", ExternalLinkParser.Parse("tel:123,456") is null);
foreach (var bad in new[] { "tel:123;ext=22", "tel:123;phone-context=abc", "tel:*123%23", "tel:12abc34", "tel:12+34", "tel:123%ZZ", "tel:123#fragment", "tel:123?x=1", "tel:12", "tel:123%0A", "tel://123", "tel:////123", "tel:+44 (0) 20 7946 0123" }) Check("invalid " + bad, ExternalLinkParser.Parse(bad) is null);
Check("clean international trunk", PhoneNumberUtils.CleanDialInput("+44 (0) 20 7946 0123") == "+442079460123");
Check("clean star hash and ASCII digits", PhoneNumberUtils.CleanDialInput("*123#") == "*123#");
Check("semantic match international", PhoneNumberUtils.IsSemanticMatch("+1 202 555 0123", "+12025550123"));
Check("different numbers do not match", !PhoneNumberUtils.IsSemanticMatch("+12025550123", "+12025550124"));
Check("contact initials", ContactHelper.GetInitials("Žluťoučký Test") == "ŽT");
Check("numeric contact has no initials", ContactHelper.GetInitials("+1 202 555 0123") == "");
ActivationChecks.Run(Check);
await CoordinatorChecks.Run(Check);
await DialSubmissionChecks.Run(Check);
await DialContextChecks.Run(Check);
await DialFixChecks.Run(Check);
await GoogleContactsChecks.Run(Check);
await CallOutboxChecks.Run(Check);
RetentionChecks.Run(Check);
await OutboxReviewChecks.Run(Check);
await HubSpotWritebackChecks.Run(Check);
CompassNoteChecks.Run(Check);
await CrmWritebackReviewChecks.Run(Check);
await IntegrationReviewChecks.Run(Check);
await CompassWritebackChecks.Run(Check);
await CallEventChecks.Run(Check);
SalesCockpitChecks.Run(Check);
Console.WriteLine($"{total - failures}/{total} passed; {failures} failed");
return failures == 0 ? 0 : 1;
