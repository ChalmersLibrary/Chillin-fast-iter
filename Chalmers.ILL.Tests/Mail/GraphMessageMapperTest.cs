using System.Collections.Generic;
using Chalmers.ILL.Mail;
using Chalmers.ILL.Models.Mail;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Mail
{
    [TestClass]
    public class GraphMessageMapperTest
    {
        // Parsed the way MicrosoftGraphMailWebApi gets it: DeserializeObject<dynamic>, which turns
        // receivedDateTime into a date.
        private static JObject Message(string json) => (JObject)JsonConvert.DeserializeObject<dynamic>(json);

        [TestMethod]
        public void OrdinaryMessage_IsMapped()
        {
            var m = GraphMessageMapper.ToMailQueueModel(Message(@"{
                ""id"": ""AAMk1"",
                ""subject"": ""Svar #cthb-12345678-100001"",
                ""receivedDateTime"": ""2026-12-11T08:15:30Z"",
                ""hasAttachments"": false,
                ""body"": { ""content"": ""<p>Hej</p>"" },
                ""from"": { ""emailAddress"": { ""name"": ""Låntagare Lund"", ""address"": ""lantagare@example.invalid"" } },
                ""toRecipients"": [ { ""emailAddress"": { ""address"": ""chillin+cthb-12345678-100001@example.invalid"" } } ]
            }"), new List<MailAttachment>());

            Assert.AreEqual("AAMk1", m.Id);
            Assert.AreEqual("chillin+cthb-12345678-100001@example.invalid", m.To);
            Assert.AreEqual("lantagare@example.invalid", m.From);
            Assert.AreEqual("Låntagare Lund", m.Sender);
            Assert.AreEqual("Svar #cthb-12345678-100001", m.Subject);
            Assert.AreEqual("2026-12-11 08:15", m.DateTimeReceived);
            StringAssert.Contains(m.MessageBody, "Hej");
            Assert.IsNull(m.ParseErrorMessage);
        }

        // Sent only as Bcc: Graph has no toRecipients at all. Used to throw on toRecipients[0].
        [TestMethod]
        public void BccOnlyMessage_HasEmptyTo_InsteadOfFailing()
        {
            var m = GraphMessageMapper.ToMailQueueModel(Message(@"{
                ""id"": ""AAMk2"", ""subject"": ""Leverans"", ""receivedDateTime"": ""2026-12-11T08:15:30Z"",
                ""body"": { ""content"": ""x"" },
                ""from"": { ""emailAddress"": { ""name"": ""Leverantör"", ""address"": ""lev@example.invalid"" } },
                ""toRecipients"": []
            }"), null);

            Assert.AreEqual("", m.To);
            Assert.AreEqual("lev@example.invalid", m.From);
            Assert.IsNotNull(m.Attachments);
        }

        [TestMethod]
        public void MessageWithoutSenderOrSubject_IsMapped()
        {
            var m = GraphMessageMapper.ToMailQueueModel(Message(@"{ ""id"": ""AAMk3"", ""body"": { ""content"": """" } }"), null);

            Assert.AreEqual("AAMk3", m.Id);
            Assert.AreEqual("", m.From);
            Assert.AreEqual("", m.Sender);
            Assert.AreEqual("", m.Subject);
            Assert.AreEqual("", m.To);
        }

        [TestMethod]
        public void UnreadableMessage_KeepsWhatIsNeededToForwardAndRemoveIt()
        {
            var m = GraphMessageMapper.Unreadable(Message(@"{ ""id"": ""AAMk4"", ""subject"": ""Konstig"" }"), "trasig bilaga");

            Assert.AreEqual("AAMk4", m.Id);
            Assert.AreEqual("Konstig", m.Subject);
            StringAssert.Contains(m.ParseErrorMessage, "trasig bilaga");
            Assert.AreEqual(0, m.Attachments.Count);
        }
    }
}
