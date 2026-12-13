using System;
using CourseGuard.Backend.Config;
using System.Windows.Forms;
using CourseGuard.Backend.Data;
using CourseGuard.Frontend.Forms.Admin;
using CourseGuard.Frontend.Helpers;

namespace CourseGuard
{
    internal static class Program
    {
        /// <summary>
        ///  The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main()
        {
            using var singleInstance = SingleInstanceGuard.TryAcquire();
            if (singleInstance == null)
            {
                SingleInstanceGuard.SignalExistingInstance();
                return;
            }
            singleInstance.StartActivationListener();

            ApplicationConfiguration.Initialize();
            AppEnvironment.LoadDotEnvIfExists();

            try
            {
                if (WindowsAppUpdate.TryUpdateAtStartup(AppEnvironment.GetOptional("COURSEGUARD_API_URL")))
                    return;

                // Ensure default seed accounts exist (e.g. student/admin123)
                if (!CourseGuard.Backend.Services.ServerApiClient.Enabled)
                    new CourseGuardDbContext("").EnsureSeedAccounts();
                System.Windows.Forms.Application.Run(new RedirectForm());
            }
            catch (InvalidOperationException ex)
            {
                CourseGuard.Frontend.Theme.MetaTheme.ShowModernDialog(
                    $"{ex.Message}\n\nVui lòng cấu hình biến môi trường trước khi chạy app.",
                    "Thiếu cấu hình môi trường",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }
}
