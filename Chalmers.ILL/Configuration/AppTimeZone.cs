using System;

namespace Chalmers.ILL.Configuration
{
    // The orders hold the server's wall clock (DateTime.Now): follow-up dates typed in Swedish
    // time, "today" for the reminder mails, the anonymization age limit. On Windows App Service
    // that was Swedish time via WEBSITE_TIME_ZONE; on Linux App Service the process runs in UTC
    // and that setting does nothing, and the devcontainer runs in whatever the host has. So the
    // app sets its own time zone from configuration (Chillin:TimeZone, default Europe/Stockholm)
    // before anything reads the clock - the same in development, e2e and production, without an
    // App Setting someone has to remember.
    //
    // .NET on Linux resolves TimeZoneInfo.Local from the TZ environment variable as the managed
    // runtime sees it, so setting it in-process and clearing the cache is enough. Windows ignores
    // TZ; Chillin only runs on Linux.
    public static class AppTimeZone
    {
        public const string DefaultId = "Europe/Stockholm";

        // Returns a line for the log: what the time zone is now, or why it couldn't be set.
        public static string Apply(string configuredId)
        {
            var id = string.IsNullOrWhiteSpace(configuredId) ? DefaultId : configuredId.Trim();

            if (TimeZoneInfo.Local.Id == id)
                return "Tidszon: " + id + ".";

            try
            {
                TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception e) when (e is TimeZoneNotFoundException || e is InvalidTimeZoneException)
            {
                return "VARNING: tidszonen \"" + id + "\" finns inte på servern (tzdata?). Appen kör i " + TimeZoneInfo.Local.Id + " - alla tider blir fel.";
            }

            var previous = TimeZoneInfo.Local.Id;
            Environment.SetEnvironmentVariable("TZ", id);
            TimeZoneInfo.ClearCachedData();

            return TimeZoneInfo.Local.Id == id
                ? "Tidszon: " + id + " (servern hade " + previous + ")."
                : "VARNING: kunde inte byta tidszon till " + id + ". Appen kör i " + TimeZoneInfo.Local.Id + " - alla tider blir fel.";
        }
    }
}
