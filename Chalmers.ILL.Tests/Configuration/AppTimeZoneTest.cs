using System;
using Chalmers.ILL.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Configuration
{
    [TestClass]
    public class AppTimeZoneTest
    {
        [TestCleanup]
        public void RestoreStockholm()
        {
            // The app itself runs in Stockholm time (Program.cs applies it whenever a test starts
            // the app), so that is the state to leave behind.
            AppTimeZone.Apply(AppTimeZone.DefaultId);
        }

        [TestMethod]
        public void NothingConfigured_RunsInSwedishTime()
        {
            AppTimeZone.Apply("UTC");

            var message = AppTimeZone.Apply(null);

            Assert.AreEqual("Europe/Stockholm", TimeZoneInfo.Local.Id);
            StringAssert.StartsWith(message, "Tidszon: Europe/Stockholm");
            // Midsummer: Swedish summer time is UTC+2.
            var noonUtc = new DateTime(2026, 6, 19, 12, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(14, noonUtc.ToLocalTime().Hour);
        }

        [TestMethod]
        public void ConfiguredZone_IsUsed()
        {
            AppTimeZone.Apply("America/Los_Angeles");

            Assert.AreEqual("America/Los_Angeles", TimeZoneInfo.Local.Id);
        }

        [TestMethod]
        public void UnknownZone_KeepsTheCurrentOneAndSaysSo()
        {
            AppTimeZone.Apply("Europe/Stockholm");

            var message = AppTimeZone.Apply("Mars/Olympus_Mons");

            Assert.AreEqual("Europe/Stockholm", TimeZoneInfo.Local.Id);
            StringAssert.StartsWith(message, "VARNING");
        }
    }
}
