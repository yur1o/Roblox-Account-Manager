using log4net.Core;
using log4net.Layout;
using System.IO;
using System.Text.RegularExpressions;

namespace RBX_Alt_Manager.Classes
{
    // Scrubs secrets from every log line in one place instead of at each Logger call.
    public class RedactingPatternLayout : PatternLayout
    {
        private const string Mask = "[REDACTED]";

        private static readonly (Regex Pattern, string Replacement)[] Rules =
        {
            (new Regex(@"_\|WARNING:-DO-NOT-SHARE-THIS\.[^\s""';,<>]+", RegexOptions.Compiled), Mask), // .ROBLOSECURITY value
            (new Regex(@"(ROBLOSECURITY[""']?\s*[=:]\s*[""']?)[^\s""';,<>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase), "$1" + Mask), // cookie in any other format
            (new Regex(@"((?:rbx-authentication-ticket|x-csrf-token|authentication-ticket|SecurityToken)[""']?\s*[=:]\s*[""']?)[^\s""';,<>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase), "$1" + Mask),
            (new Regex(@"(gameinfo:)[^+\s>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase), "$1" + Mask), // ticket inside a roblox-player: link
            (new Regex(@"(discord(?:app)?\.com/api/webhooks/)[^\s""'<>]+", RegexOptions.Compiled | RegexOptions.IgnoreCase), "$1" + Mask), // Discord webhook URL (id and token)
            (new Regex(@"(password[""']?\s*[=:]\s*)(?:""[^""]*""|'[^']*'|[^\s&,;}]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase), "$1" + Mask),
        };

        public static string Redact(string Text)
        {
            if (string.IsNullOrEmpty(Text)) return Text;

            foreach (var Rule in Rules)
                Text = Rule.Pattern.Replace(Text, Rule.Replacement);

            return Text;
        }

        // Exceptions must go through Format too, otherwise the appender would append them unredacted.
        public override bool IgnoresException => false;

        public override void Format(TextWriter writer, LoggingEvent loggingEvent)
        {
            using (var Buffer = new StringWriter())
            {
                base.Format(Buffer, loggingEvent);

                if (loggingEvent.GetExceptionString() is string Exception && Exception.Length > 0)
                    Buffer.Write(Exception);

                writer.Write(Redact(Buffer.ToString()));
            }
        }
    }
}
