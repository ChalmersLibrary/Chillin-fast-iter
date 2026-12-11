using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;
using Chalmers.ILL.OrderItems;
using Chalmers.ILL.SignalR;
using Chalmers.ILL.Mail;
using Chalmers.ILL.UmbracoApi;
using Chalmers.ILL.Models;
using Chalmers.ILL.Configuration;

namespace Chalmers.ILL.Controllers.SurfaceControllers
{
    // Called by an external cron server with no user login (see IsRequestAuthorized's IP check
    // below), so it must be exempt from the global AuthorizeAttribute or the cron server just
    // gets redirected to the login page and every automated job silently stops running.
    [AllowAnonymous]
    public class SystemSurfaceController : Controller
    {
        public static int TIME_BASED_UPDATE_OF_ORDER_EVENT_TYPE { get { return 19; } }
        public static int ANONYMIZATION_OF_ORDER_EVENT_TYPE { get { return 30; } }

        private static readonly log4net.ILog _log = log4net.LogManager.GetLogger(typeof(SystemSurfaceController));

        // One run of each job at a time. A slow run, the cron server retrying after its HTTP
        // timeout and the manual button can otherwise overlap: two mail polls both making orders
        // of the same mail before either has archived it, two mail runs both sending a reminder.
        // Static because a controller is made per request; enough because the app is single-instance.
        private static readonly System.Threading.SemaphoreSlim _updateRunning = new System.Threading.SemaphoreSlim(1, 1);
        private static readonly System.Threading.SemaphoreSlim _mailRunning = new System.Threading.SemaphoreSlim(1, 1);

        IOrderItemManager _orderItemManager;
        INotifier _notifier;
        IMailWebApi _exchangeMailWebApi;
        IChillinOrderConfiguration _orderConfig;
        ISourceFactory _sourceFactory;
        IOrderItemSearcher _orderItemsSearcher;
        IAutomaticMailSendingEngine _automaticMailSendingEngine;
        IChillinConfiguration _config;

        public SystemSurfaceController(IOrderItemManager orderItemManager, INotifier notifier, IMailWebApi exchangeMailWebApi,
            IChillinOrderConfiguration orderConfig, ISourceFactory sourceFactory, IOrderItemSearcher orderItemsSearcher,
            IAutomaticMailSendingEngine automaticMailSendingEngine, IChillinConfiguration config)
        {
            _orderItemManager = orderItemManager;
            _notifier = notifier;
            _exchangeMailWebApi = exchangeMailWebApi;
            _orderConfig = orderConfig;
            _sourceFactory = sourceFactory;
            _orderItemsSearcher = orderItemsSearcher;
            _automaticMailSendingEngine = automaticMailSendingEngine;
            _config = config;
        }

        /// <summary>
        /// Updates the system.
        /// Checks if statuses should be changed, if something should be notified, polls sources, etc.
        /// </summary>
        /// <remarks>Should be called regularly.</remarks>
        /// <returns>Json</returns>
        [HttpPost]
        public ActionResult Update()
        {
            List<SourcePollingResult> res = new List<SourcePollingResult>();

            try
            {
                if (IsRequestAuthorized() && IndexIsRebuilding("den regelbundna uppdateringen"))
                {
                    // Nothing - the next call after the rebuild does it.
                }
                else if (IsRequestAuthorized() && !_updateRunning.Wait(0))
                {
                    _log.Warn("Hoppar över den regelbundna uppdateringen: den förra körningen pågår fortfarande.");
                }
                else if (IsRequestAuthorized())
                {
                    try
                    {
                        ConvertOrdersWithExpiredFollowUpDateAndCertainStatusToNewStatus();

                        SignalExpiredFollowUpDates();

                        AnonymizeOldOrderItems();

                        foreach (var source in _sourceFactory.Sources())
                        {
                            try
                            {
                                res.Add(source.Poll());
                            }
                            catch (Exception e)
                            {
                                _log.Error("Error while polling source.", e);
                            }
                        }
                    }
                    finally
                    {
                        _updateRunning.Release();
                    }
                }
            }
            catch (Exception e)
            {
                _log.Error("Error while running regular update.", e);
            }

            return Json(res);
        }

        /// <summary>
        /// Send out all the automatic e-mails that should be sent out.
        /// </summary>
        /// <remarks>Should be called once a day.</remarks>
        /// <returns>Json</returns>
        [HttpPost]
        public ActionResult SendOutAutomaticMailsThatAreDue()
        {
            var res = new ResultResponseWithData();

            try
            {
                if (IsRequestAuthorized() && IndexIsRebuilding("utskicket av automatiska mail"))
                {
                    res.Success = false;
                    res.Message = "Sökindexet byggs om - inga mail skickas förrän det är klart.";
                }
                else if (IsRequestAuthorized() && !_mailRunning.Wait(0))
                {
                    _log.Warn("Hoppar över utskicket av automatiska mail: det förra utskicket pågår fortfarande.");
                    res.Success = false;
                    res.Message = "Utskicket pågår redan - inga mail skickas två gånger.";
                }
                else if (IsRequestAuthorized())
                {
                    IEnumerable<MailOperationResult> mailOperationResults;
                    try
                    {
                        mailOperationResults = _automaticMailSendingEngine.SendOutMailsThatAreDue().ToList();
                    }
                    finally
                    {
                        _mailRunning.Release();
                    }
                    res.Success = true;

                    foreach (var mailOperationResult in mailOperationResults)
                    {
                        res.Success &= mailOperationResult.Success;
                    }

                    res.Data = mailOperationResults;

                    if (res.Success)
                    {
                        res.Message = "Successfully processed all the pending mail operations.";
                    }
                    else
                    {
                        res.Message = "One or more mail operations failed.";
                    }
                }
                else
                {
                    res.Success = false;
                    res.Message = "Failed to send out mail.";
                }
            }
            catch (Exception e)
            {
                res.Success = false;
                res.Message = "Failed to send out mail: " + e.Message;
            }

            try
            {
                if (IsRequestAuthorized())
                {
                    _automaticMailSendingEngine.RemoveOldSentMails();
                }
                else
                {
                    _log.Warn("Request was not authorized when trying to clean old sent mails.");
                }
            }
            catch (Exception e)
            {
                _log.Error("Encountered error when cleaning old sent mails.", e);
            }

            return Json(res);
        }

        #region Private methods.

        // Every job here finds its orders through the search index (and the mail source binds
        // incoming mail to orders through it), so while it's being rebuilt they'd only see part
        // of the orders - a missed reminder, or a mail not bound to its order. They wait instead.
        private bool IndexIsRebuilding(string job)
        {
            if (!_orderItemsSearcher.Status.Rebuilding)
                return false;

            _log.Warn("Hoppar över " + job + ": sökindexet byggs om.");
            return true;
        }

        // Who may run the jobs: localhost, the cron server's IP, and - only where the manual
        // buttons are shown (ShowManualMailFetchingTools, i.e. test servers) - a logged-in
        // Administrator pressing them. Until 2026-12-04 any request whose host name was
        // Chillin:TestServer passed, from anywhere; that is what the buttons relied on.
        private bool IsRequestAuthorized()
        {
            var isLocalhost = Request.Host.Host == "localhost";

            // ForwardedHeadersMiddleware (Program.cs) already folds X-Forwarded-For into
            // Connection.RemoteIpAddress, so no manual header parsing is needed here (fas 2).
            var clientIpAddr = Request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? string.Empty;

            var allowedIp = _config.CronServerIpAddress;
            var isCronServer = !String.IsNullOrWhiteSpace(allowedIp) && clientIpAddr == allowedIp;

            var isManualRun = _config.ShowManualMailFetchingTools
                && User?.Identity?.IsAuthenticated == true
                && User.Claims.Any(c => c.Type == System.Security.Claims.ClaimTypes.Role
                    && string.Equals(c.Value, Chalmers.ILL.Members.FileRoleProvider.AdministratorRole, StringComparison.OrdinalIgnoreCase));

            var res = isLocalhost || isCronServer || isManualRun;

            if (!res)
            {
                _log.Warn("Denied access to system APIs for IP: " + clientIpAddr);
            }

            return res;
        }

        private void SignalExpiredFollowUpDates()
        {
            try
            {
                var query = @"status:03\:Beställd AND 
                    followUpDate:[" + DateTime.Now.AddMinutes(-60).ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + " TO " + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + "]";

                // Search for our items and signal the ones that have expired recently.
                var results = _orderItemsSearcher.Search(query);
                foreach (var item in results)
                {
                    // -1 means that we haven't checked edited by properly and should disregard it
                    var memberId = -1;
                    _notifier.UpdateOrderItemUpdate(item.NodeId, memberId.ToString(), "", true, true);
                }
            }
            catch (Exception e)
            {
                _log.Error("Failed to signal expired follow up dates.", e);
            }
        }

        // One order at a time: an order that fails (gone since it was indexed, unreadable file)
        // is logged and skipped. It used to end the whole regular update, mail polling included,
        // at every run for as long as that order matched.
        private void ConvertOrdersWithExpiredFollowUpDateAndCertainStatusToNewStatus()
        {
            var query = @"status:04\:Väntar AND 
                followUpDate:[1975-01-01T00:00:00.000Z TO " + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + "]";

            // -1 means that we haven't checked edited by properly and should disregard it
            var memberId = -1;

            var atgardaStatus = _orderConfig.GetAvailableStatuses().FirstOrDefault(x => x.Value.Contains("Åtgärda"));
            if (atgardaStatus == null)
            {
                _log.Error("Statusen Åtgärda finns inte - inga ordrar med utgånget uppföljningsdatum ändras.");
                return;
            }

            var ids = _orderItemsSearcher.Search(query).Select(x => x.NodeId).ToList();
            foreach (var id in ids)
            {
                using var changeScope = OrderChanges.NewScope();
                try
                {
                    var eventId = _orderItemManager.GenerateEventId(TIME_BASED_UPDATE_OF_ORDER_EVENT_TYPE);
                    _orderItemManager.AddLogItem(id, "LOG", "Automatisk statusändring på grund av att uppföljningsdatum löpt ut.", eventId, false, false);
                    _orderItemManager.SetStatus(id, atgardaStatus.Id, eventId);
                    _notifier.UpdateOrderItemUpdate(id, memberId.ToString(), "", true, true);
                }
                catch (Exception e)
                {
                    _log.Error("Kunde inte ändra status på order " + id + " med utgånget uppföljningsdatum.", e);
                }
            }
        }

        private void AnonymizeOldOrderItems()
        {
            var anonymizationOrderItemDateBreakpoint = DateTime.Now.AddYears(-1);
            var anonymizationOrderItemDateBreakpointText = anonymizationOrderItemDateBreakpoint.ToString("yyyy-MM-dd");

            var query = "updateDate:[* TO " + anonymizationOrderItemDateBreakpointText + "] AND status:(\"05:Levererad\" OR \"06:Annullerad\" OR \"07:Överförd\" OR \"08:Inköpt\" OR \"10:Återsänd\" OR \"15:Förlorad?\" OR \"16:Förlorad\") AND (isAnonymizedAutomatically:false OR (!_exists_:isAnonymizedAutomatically)) AND (isAnonymized:false OR (!_exists_:isAnonymized))";
            var orderItems = _orderItemsSearcher.Search(query, 10, new string[] { "nodeId" });
            foreach (var orderItem in orderItems)
            {
                using var changeScope = OrderChanges.NewScope();
                try
                {
                    var id = orderItem.NodeId;
                    var eventId = _orderItemManager.GenerateEventId(ANONYMIZATION_OF_ORDER_EVENT_TYPE);
                    _orderItemManager.AddLogItem(id, "ANONYMISERING", "Automatisk anonymisering av order.", eventId, false, false);
                    _orderItemManager.AnonymizeOrder(id, eventId);
                }
                catch (Exception e)
                {
                    _log.Error("Kunde inte anonymisera order " + orderItem.NodeId + ".", e);
                }
            }
        }

        #endregion
    }
}