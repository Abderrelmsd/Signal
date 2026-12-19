# Signal

Multi-channel notifications: email, SMS, push and in-app, with per-tenant templates and delivery status you can query. Signal sits on top of Relay, so every notification is durable and retried.

Use it to send "welcome" emails, verification texts, push alerts and in-app messages without each product reinventing templates, retries and delivery tracking.

## Install

```bash
dotnet add package abderrelmsd.Signal
```

## Quick start

```csharp
services.AddRelay(); services.AddRelayDispatcher();
services.AddSignal();
services.AddSignalBedrockData();                                    // templates, notifications and inbox, RLS through Bedrock
services.AddSignalSmtp(o => { o.Host = "email-smtp.eu-west-1.amazonaws.com"; o.Username = "..."; o.FromAddress = "no-reply@app.com"; });
services.AddSignalTwilio(o => { o.AccountSid = "..."; o.AuthToken = "..."; o.From = "+1555..."; });
services.AddSignalFcm(o => { o.ProjectId = "my-proj"; o.ServiceAccountJson = json; });
services.AddSignalInApp();

await notifications.SendAsync(new NotificationRequest
{
    Channel = Email, TemplateKey = "welcome", Recipient = "ada@x.io",
    Data = new JsonObject { ["user"] = new JsonObject { ["name"] = "Ada" } },
    Locale = "fr-CA", IdempotencyKey = "signup-42",
});

var status = await notificationStatus.GetAsync(id);                                        // Queued -> Sent -> Delivered | Failed
await notificationStatus.RecordProviderStatusAsync(twilioSid, NotificationStatus.Delivered);   // from provider callbacks
```

## Channels

| Channel | Provider | Notes |
|---|---|---|
| Email | SMTP (works with SES) | `AddSignalSmtp` |
| SMS | Twilio REST | `AddSignalTwilio`; can use a messaging service SID and a status callback URL |
| Push | Firebase Cloud Messaging (HTTP v1) | `AddSignalFcm`; service-account JWT exchanged for an OAuth token, cached |
| In-app | Built-in inbox | `AddSignalInApp`; items go to a per-user `IInbox`, and an `IInboxNotifier` can push them live (for example through Pulse) |

Each channel is an `INotificationChannel`; add your own by implementing it.

## Templates

Templates are stored per tenant (`ITemplateStore`). For a request, Signal picks the template by **key, channel and locale**, falling back from the exact locale to the language to the invariant one, then renders `{{path}}` values from your data. HTML templates HTML-encode values, and a missing value is an error rather than an empty string. The default renderer is deliberately small and strict, and you can replace it (`ITemplateRenderer`), for example with Kiln.

**Rendering happens at send time.** What was queued is exactly what gets sent, even if someone edits the template afterwards. Template authoring screens are not part of Signal.

## Messages without a tenant

Some e-mails belong to no tenant: a password reset, or the confirmation of a new account's address. `ISystemNotificationService.SendAsync` sends these. It uses only the product's templates (`AddSignalTemplate`), never a tenant's, and refuses in-app. The message is recorded in the system context under the reserved tenant id `_system`, with its own idempotency keys. A tenant's status queries never see it; read it with `ISystemNotificationService.GetAsync`. Delivery, retries and dead letters are the same as for any other notification.

## Sender name and reply-to

For e-mail, a request can set `SenderName` (the display name, for example "Acme OÜ via Example") and `ReplyTo` (where answers go, for example a routing address for one ticket). The sending address stays the channel's. CR/LF is stripped from the name, and an invalid reply-to address, or a reply-to on another channel, is refused before anything is queued.

## Attachments

An e-mail can carry files, for example an invoice's PDF and its e-invoice XML: `NotificationRequest.Attachments` takes a list of `NotificationAttachment(FileName, ContentType, Content)`.

The files travel with the queued message, so they reach the channel exactly as they were sent. Limits:
- at most 10 files and 10 MB in all;
- e-mail only;
- every file non-empty;
- names without path separators or control characters;
- a well-formed media type.

A request outside these limits throws `InvalidAttachmentException` before anything is queued. For larger files, send a link instead.

## Reliability

Every notification is a Relay message on destination `signal:{channel}`, so each channel has its own retries with backoff, circuit breaker and dead-letter queue. Errors are classified:
- `ChannelPermanentException` (bad address, unregistered device, a 4xx that can never succeed): fails immediately and the notification is marked `Failed`.
- Anything else (auth trouble, rate limits, 5xx, timeouts) is transient and retried by Relay.

Relay's dead-letter callback is how Signal learns that a notification has finally failed.

## Delivery status

One row per notification: `Queued`, `Sent`, `Delivered` or `Failed`, with the attempt count, provider message id and last error, queryable per tenant. Provider callbacks (Twilio status webhooks, SES/SNS events, FCM receipts) update by provider id. That lookup runs in a system context, and it tolerates duplicate and out-of-order callbacks.

## Safety and idempotency

- Recipients are validated before queuing: emails through `MailAddress` with control characters rejected, E.164 phone numbers, and device-token shapes.
- CR/LF is stripped from email subjects, so header injection is not possible.
- An optional `IdempotencyKey` (per tenant) returns the original notification instead of sending twice.

## Configuration

Signal has per-provider settings.

| Provider | Options |
|---|---|
| SMTP | `Host`, `Port` (587), `UseStartTls` (true), `Username`, `Password`, `FromAddress`, `FromName`, `MessageIdDomain`, `SesConfigurationSet` |
| Twilio | `AccountSid`, `AuthToken`, `From`, `MessagingServiceSid`, `BaseAddress`, `StatusCallback` |
| FCM | `ProjectId`, `ServiceAccountJson`, `BaseAddress` |

## Verification status

SMTP was verified with a fake transport (message construction and error mapping), Twilio and FCM against fake HTTP servers, including a verified RS256 service-account JWT. Nothing has been exercised against a live provider or a real SMTP server. Persistence was verified on EF InMemory, and the RLS DDL is asserted from the generated script.

## Depends on

Relay, plus Bedrock for the Postgres-backed stores.
