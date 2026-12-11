using System.Collections.Generic;
using System.Linq;
using Chalmers.ILL.Models.Mail;
using Newtonsoft.Json.Linq;

namespace Chalmers.ILL.Mail
{
    // One Graph message (as listed from the inbox) to a MailQueueModel. Separate from
    // MicrosoftGraphMailWebApi so the mapping can be tested without Graph.
    //
    // Graph leaves fields out rather than sending them empty: a mail sent only as Bcc has no
    // toRecipients, a draft-like or system message may have no from. Those are ordinary mails and
    // map to empty strings; until 2026-12 they threw, and the try/catch around the whole inbox
    // listing then silently dropped every message after them.
    public static class GraphMessageMapper
    {
        public static MailQueueModel ToMailQueueModel(JObject message, List<MailAttachment> attachments)
        {
            var m = new MailQueueModel();

            var body = (string)message.SelectToken("body.content") ?? "";

            // Parses the hidden "chalmers.ill.orderitem" div (if present) into
            // PatronName/PatronEmail/PatronCardNo/OriginalOrder/IsPurchaseRequest/DeliveryLibrary,
            // and always sets MessageBody from the plain-text rendering. Shared with
            // Isolated.FileMailWebApi so the fake exercises the same parsing rules.
            IncomingMailParser.ParseIncomingMailBody(m, body);

            m.Id = (string)message["id"];
            m.To = (string)(message["toRecipients"] as JArray)?.FirstOrDefault()?.SelectToken("emailAddress.address") ?? "";
            m.From = (string)message.SelectToken("from.emailAddress.address") ?? "";
            m.Sender = (string)message.SelectToken("from.emailAddress.name") ?? "";
            m.Debug = body;
            m.Subject = (string)message["subject"] ?? "";
            m.DateTimeReceived = ReceivedForArchive(message["receivedDateTime"]);
            m.Attachments = attachments ?? new List<MailAttachment>();
            return m;
        }

        // A message that could not be read at all still has to leave the inbox, or it is read -
        // and fails - at every poll. ChalmersOrderItemsMailSource treats it as ERROR: forwarded
        // for manual handling and removed.
        public static MailQueueModel Unreadable(JObject message, string reason)
        {
            return new MailQueueModel
            {
                Id = (string)message?["id"],
                To = "",
                From = (string)message?.SelectToken("from.emailAddress.address") ?? "",
                Sender = (string)message?.SelectToken("from.emailAddress.name") ?? "",
                Subject = (string)message?["subject"] ?? "",
                Debug = (string)message?.SelectToken("body.content") ?? "",
                Attachments = new List<MailAttachment>(),
                ParseErrorMessage = "Chillin kunde inte läsa mailet och har skickat det vidare för manuell hantering. Orsak: " + reason,
            };
        }

        // "2026-12-11T08:15:00Z" -> "2026-12-11 08:15", the format ArchiveMailMessage parses.
        private static string ReceivedForArchive(JToken received)
        {
            if (received == null || received.Type == JTokenType.Null)
                return "";
            var text = received.Type == JTokenType.Date
                ? received.ToObject<System.DateTime>().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                : received.ToString();
            text = text.Replace("T", " ");
            return text.Length > 16 ? text.Remove(16).Trim() : text.Trim();
        }
    }
}
