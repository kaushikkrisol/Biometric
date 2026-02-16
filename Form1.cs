using NLog;
using NLog.Common;
using NLog.Config;
using System;
using System.Configuration;
using System.Data.SqlClient;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using zkemkeeper;

namespace Biometirc
{
    public partial class Form1 : Form
    {
        private static readonly Logger log = LogManager.GetCurrentClassLogger();
        private readonly CZKEM device = new CZKEM();

        private readonly string ip = ConfigurationManager.AppSettings["DeviceIP"];
        private readonly int port = int.Parse(ConfigurationManager.AppSettings["DevicePort"]);
        private readonly int machineNo = int.Parse(ConfigurationManager.AppSettings["MachineNo"]);
        private readonly int machineID = int.Parse(ConfigurationManager.AppSettings["BiometricMachineID"]);
        private readonly int maxRetry = int.Parse(ConfigurationManager.AppSettings["MaxRetry"] ?? "3");
        private readonly int retryDelaySec = int.Parse(ConfigurationManager.AppSettings["RetryDelaySeconds"] ?? "3");

        private readonly string connStr = ConfigurationManager.ConnectionStrings["SqlDb"].ConnectionString;

        public Form1()
        {
            InitializeComponent();
        }

        private async void Form1_Load(object sender, EventArgs e)
        {
            // 1) Force NLog internal troubleshooting
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var logDir = Path.Combine(appData, "Biometirc", "logs");
            Directory.CreateDirectory(logDir);

            InternalLogger.LogLevel = LogLevel.Trace;
            InternalLogger.LogFile = Path.Combine(logDir, "nlog-internal-code.log"); // extra internal log
            InternalLogger.IncludeTimestamp = true;

            // 2) Force-load config from output folder
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var nlogPath = Path.Combine(baseDir, "NLog.config");

            // show on UI where it is loading from
            UILog("BaseDir: " + baseDir);
            UILog("Loading NLog.config: " + nlogPath);

            LogManager.Configuration = new XmlLoggingConfiguration(nlogPath);

            // 3) Hard test log (must write)
            log.Info("TEST: NLog file write check");
            LogManager.Flush();

            UILog("TEST log written. Now check AppData logs folder.");

            // run your sync
            await Task.Run(() => SyncAttendance());
        }

        // ---------- UI logger ----------
        private void UILog(string msg)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(UILog), msg);
                return;
            }

            txtLog.AppendText($"{DateTime.Now:HH:mm:ss}  {msg}{Environment.NewLine}");
        }

        private void Info(string message)
        {
            log.Info(message);
            UILog(message);
        }

        private void Err(string message, Exception ex = null)
        {
            if (ex == null) log.Error(message);
            else log.Error(ex, message);

            UILog("❌ " + message + (ex != null ? " | " + ex.Message : ""));
        }

        // ---------- Main sync ----------
        private void SyncAttendance()
        {
            int processed = 0, inserted = 0, skipped = 0;

            try
            {
                Info("Starting attendance sync...");

                // Retry connection
                bool connected = false;
                for (int attempt = 1; attempt <= maxRetry; attempt++)
                {
                    Info($"Connecting to device... attempt {attempt}/{maxRetry}");
                    connected = device.Connect_Net(ip, port);
                    if (connected) break;

                    Err("Device connection failed.");
                    System.Threading.Thread.Sleep(retryDelaySec * 1000);
                }

                if (!connected)
                {
                    Err("Device connection FAILED after retries. Check IP/Port/Firewall.");
                    return;
                }

                Info("Device connected successfully.");

                // Disable device while reading
                device.EnableDevice(machineNo, false);
                Info("Device disabled for reading.");

                if (!device.ReadAllGLogData(machineNo))
                {
                    Err("ReadAllGLogData failed (device refused / permission / connection issue).");
                    return;
                }

                Info("Reading logs started...");

                using (SqlConnection con = new SqlConnection(connStr))
                {
                    con.Open();
                    Info("SQL connection opened.");

                    string enroll;
                    int verify, io, y, m, d, h, min, s;
                    int work = 0;

                    while (device.SSR_GetGeneralLogData(
                        machineNo,
                        out enroll,
                        out verify,
                        out io,
                        out y,
                        out m,
                        out d,
                        out h,
                        out min,
                        out s,
                        ref work))
                    {
                        processed++;

                        DateTime logTime;
                        try
                        {
                            logTime = new DateTime(y, m, d, h, min, s);
                        }
                        catch
                        {
                            skipped++;
                            Err($"Invalid datetime from device for Enroll={enroll} => {y}-{m}-{d} {h}:{min}:{s}");
                            continue;
                        }

                        if (InsertIfNotExists(con, enroll, logTime))
                            inserted++;
                        else
                            skipped++;

                        // Update UI every 100 rows (avoid slow UI)
                        if (processed % 100 == 0)
                            Info($"Progress: processed={processed}, inserted={inserted}, skipped={skipped}");
                    }
                }

                Info($"Sync completed. Processed={processed}, Inserted={inserted}, Skipped={skipped}");
            }
            catch (Exception ex)
            {
                Err("SYNC FAILED", ex);
            }
            finally
            {
                try { device.EnableDevice(machineNo, true); } catch { }
                try { device.Disconnect(); } catch { }
                Info("Device disconnected.");
            }
        }

        // Returns true if inserted, false if already exists
        private bool InsertIfNotExists(SqlConnection con, string empCode, DateTime logTime)
        {
            try
            {
                // Check duplicate
                const string checkSql = @"
SELECT TOP 1 1
FROM AttendanceBioMetric
WHERE Employee_Code = @emp
AND Attendance_Date_With_Time = @dt";

                using (SqlCommand check = new SqlCommand(checkSql, con))
                {
                    check.Parameters.AddWithValue("@emp", empCode);
                    check.Parameters.AddWithValue("@dt", logTime);

                    var exists = check.ExecuteScalar();
                    if (exists != null) return false;
                }

                // Insert
                const string insSql = @"
INSERT INTO AttendanceBioMetric
(BiometricMachine_ID, Employee_Code, Attendance_Date_With_Time, Created_Date, Status)
VALUES
(@mid, @emp, @dt, GETDATE(), 0)";

                using (SqlCommand cmd = new SqlCommand(insSql, con))
                {
                    cmd.Parameters.AddWithValue("@mid", machineID);
                    cmd.Parameters.AddWithValue("@emp", empCode);
                    cmd.Parameters.AddWithValue("@dt", logTime);
                    cmd.ExecuteNonQuery();
                }

                // (Optional) uncomment if you want each insert in UI
                // Info($"Inserted: {empCode} {logTime:yyyy-MM-dd HH:mm:ss}");

                return true;
            }
            catch (Exception ex)
            {
                Err($"Insert failed for {empCode} {logTime:yyyy-MM-dd HH:mm:ss}", ex);
                return false;
            }
        }

        private void Form1_Load_1(object sender, EventArgs e)
        {

        }
    }
}
