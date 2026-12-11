using System;
using System.Collections.Generic;
using System.Linq;
using Chalmers.ILL.Templates;
using Chalmers.ILL.Models.Mail;
using Chalmers.ILL.OrderItems;
using Chalmers.ILL.Models;

namespace Chalmers.ILL.Mail
{
    public class AutomaticMailSendingEngine : IAutomaticMailSendingEngine
    {
        public static int EVENT_TYPE { get { return 15; } }

        IOrderItemSearcher _orderItemSearcher;
        ITemplateService _templateService;
        IOrderItemManager _orderItemManager;
        IMailService _mailService;

        public AutomaticMailSendingEngine(IOrderItemSearcher orderItemSearcher, ITemplateService templateService, IOrderItemManager orderItemManager,
            IMailService mailService)
        {
            _orderItemSearcher = orderItemSearcher;
            _templateService = templateService;
            _orderItemManager = orderItemManager;
            _mailService = mailService;
        }

        public IEnumerable<MailOperationResult> SendOutMailsThatAreDue()
        {
            var res = new List<MailOperationResult>();

            // Grab the date and use it for all e-mails during this run.
            var now = DateTime.Now;

            var orderItems = GetOrderItemsThatAreRelevantForAutomaticMailSending();

            var delayedMailOperations = new List<DelayedMailOperation>();

            foreach (var orderItem in orderItems)
            {
                var dueDate = orderItem.DueDate;
                var deliveryDate = orderItem.DeliveryDate;
                var status = orderItem.Status;

                var delayedMailOperation = new DelayedMailOperation(
                    orderItem.NodeId,
                    orderItem.OrderId,
                    orderItem.PatronName,
                    orderItem.PatronEmail);

                if (status.Contains("Utlånad") || status.Contains("Krävd"))
                {
                    var reminder = ReminderDue(status, dueDate, now);
                    if (reminder != null)
                    {
                        var fullOrderItem = _orderItemManager.GetOrderItem(orderItem.NodeId);
                        if (!AlreadySent(fullOrderItem, reminder))
                        {
                            delayedMailOperation.Mail.message = _templateService.GetTemplateData(reminder.Template, fullOrderItem);
                            delayedMailOperation.LogMessages.Add(new LogMessage("MAIL_NOTE", reminder.Note + " till " + delayedMailOperation.Mail.recipientEmail));
                            delayedMailOperation.LogMessages.Add(new LogMessage("MAIL", delayedMailOperation.Mail.message));
                            delayedMailOperation.ShouldBeProcessed = true;
                        }
                    }
                    else if (now.Date >= dueDate.AddDays(17).Date)
                    {
                        delayedMailOperation.LogMessages.Add(new LogMessage("LOG", "Bok mycket försenad."));
                        delayedMailOperation.Mail = null;
                        delayedMailOperation.NewStatus = "02:Åtgärda";
                        delayedMailOperation.ShouldBeProcessed = true;
                    }
                }
                else if (status.Contains("Transport"))
                {
                    if (now.Date >= AddBusinessDays(deliveryDate, 4).Date)
                    {
                        delayedMailOperation.LogMessages.Add(new LogMessage("LOG", "Transport antas vara genomförd."));
                        delayedMailOperation.Mail.message = _templateService.GetTemplateData("ArticleAvailableInInfodiskMailTemplate", _orderItemManager.GetOrderItem(orderItem.NodeId));
                        delayedMailOperation.LogMessages.Add(new LogMessage("MAIL_NOTE", "Skickat automatiskt leveransmail till " + delayedMailOperation.Mail.recipientEmail));
                        delayedMailOperation.LogMessages.Add(new LogMessage("MAIL", delayedMailOperation.Mail.message));
                        delayedMailOperation.NewStatus = "05:Levererad";
                        delayedMailOperation.ShouldBeProcessed = true;
                    }
                }

                if (delayedMailOperation.ShouldBeProcessed)
                {
                    delayedMailOperations.Add(delayedMailOperation);
                }
            }

            // Send out all the delayed mails now, so that the IndexReader is not used and gets broken.
            foreach (var delayedMailOperation in delayedMailOperations) {
                var mailOperationResult = new MailOperationResult()
                {
                    Success = true,
                    Message = "Mail operation successfull.",
                    MailOperation = delayedMailOperation
                };
                try
                {
                    var eventId = _orderItemManager.GenerateEventId(EVENT_TYPE);

                    if (delayedMailOperation.Mail != null)
                    {
                        _mailService.SendMail(delayedMailOperation.Mail);
                    }

                    for (int i = 0; i < delayedMailOperation.LogMessages.Count; i++)
                    {
                        var logMsg = delayedMailOperation.LogMessages[i];
                        var shouldReindexAndSignal = String.IsNullOrWhiteSpace(delayedMailOperation.NewStatus) && i == delayedMailOperation.LogMessages.Count - 1;
                        _orderItemManager.AddLogItem(delayedMailOperation.InternalOrderId, logMsg.type, logMsg.message, eventId, shouldReindexAndSignal, shouldReindexAndSignal);
                    }

                    if (!String.IsNullOrWhiteSpace(delayedMailOperation.NewStatus))
                    {
                        _orderItemManager.SetStatus(delayedMailOperation.InternalOrderId, delayedMailOperation.NewStatus, eventId, true, true);
                    }
                }
                catch (Exception e)
                {
                    mailOperationResult.Success = false;
                    mailOperationResult.Message = "Delayed mail operation failed: " + e.Message;
                }
                res.Add(mailOperationResult);
            }

            return res;
        }

        public void RemoveOldSentMails()
        {
            _mailService.DeleteOldMessagesFromFolder("sentitems", DateTime.Now.AddYears(-1));
        }

        public static DateTime AddBusinessDays(DateTime date, int days)
        {
            var res = date;
            var totalBusinessDaysToAdd = days;
            var businessDaysAddCount = 0;

            if (res.DayOfWeek == DayOfWeek.Saturday)
            {
                res = res.AddDays(1);
            }
            if (res.DayOfWeek == DayOfWeek.Sunday)
            {
                res = res.AddDays(1);
            }

            while (businessDaysAddCount < totalBusinessDaysToAdd)
            {
                res = res.AddDays(1);
                if (res.DayOfWeek == DayOfWeek.Saturday)
                {
                    res = res.AddDays(1);
                }
                if (res.DayOfWeek == DayOfWeek.Sunday)
                {
                    res = res.AddDays(1);
                }
                businessDaysAddCount += 1;
            }
            return res;
        }

        // The courtesy notice and the three reminders. Each is due from its day after the due date
        // and may be caught up for a couple of days (the daily run was skipped: an outage, a
        // search index rebuild), but never into the next one's period - a patron gets the latest
        // applicable mail, not a backlog. The courtesy notice is only sent on its own day, as
        // before: a loan shorter than five days never got one, and its text may say so.
        // Whether a mail was already sent for this loan period is read from the order's own
        // MAIL_NOTE log entries (migrated with the orders, kept by anonymization), so running the
        // job twice in a day, or right after go-live, sends nothing twice. Until 2026-12 the rule
        // was "today is exactly the day": a missed run meant a missed reminder.
        private sealed class Reminder
        {
            public string Template;
            public string Note;
            public DateTime From;
        }

        private const int CatchUpDays = 2;

        private static Reminder ReminderDue(string status, DateTime dueDate, DateTime now)
        {
            var today = now.Date;
            var due = dueDate.Date;
            var onLoan = status.Contains("Utlånad");

            if (onLoan && today == due.AddDays(-5))
                return new Reminder { Template = "CourtesyNoticeMailTemplate", Note = "Skickat automatiskt \"courtesy notice\"", From = due.AddDays(-5) };

            var reminders = new[]
            {
                (onLoan, From: due.AddDays(1), Next: due.AddDays(5), Template: "LoanPeriodOverMailTemplate", Note: "Skickat automatiskt påminnelsemail nummer ett"),
                (true, From: due.AddDays(5), Next: due.AddDays(10), Template: "LoanPeriodReallyOverMailTemplate", Note: "Skickat automatiskt påminnelsemail nummer två"),
                (true, From: due.AddDays(10), Next: due.AddDays(17), Template: "LoanPeriodReallyReallyOverMailTemplate", Note: "Skickat automatiskt påminnelsemail nummer tre"),
            };
            foreach (var r in reminders)
            {
                if (r.Item1 && today >= r.From && today < r.Next && today <= r.From.AddDays(CatchUpDays))
                    return new Reminder { Template = r.Template, Note = r.Note, From = r.From };
            }
            return null;
        }

        private static bool AlreadySent(OrderItemModel orderItem, Reminder reminder)
        {
            return orderItem?.LogItemsList != null && orderItem.LogItemsList.Any(l =>
                l.Type == "MAIL_NOTE" && l.Message != null && l.Message.StartsWith(reminder.Note) && l.CreateDate.Date >= reminder.From);
        }

        #region Private methods.

        private IEnumerable<OrderItemModel> GetOrderItemsThatAreRelevantForAutomaticMailSending()
        {
            return _orderItemSearcher.Search("status:Utlånad OR status:Krävd OR status:Transport");
        }

        #endregion
    }
}