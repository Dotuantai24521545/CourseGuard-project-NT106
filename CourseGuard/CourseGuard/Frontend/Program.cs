using System;
using System.Threading;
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
            ApplicationConfiguration.Initialize();
            Mutex instance;
            try
            {
                instance = new Mutex(false, @"Global\CourseGuard.Desktop");
            }
            catch (UnauthorizedAccessException)
            {
                ShowAlreadyRunning();
                return;
            }
            using (instance)
                RunSingleInstance(instance);
        }

        private static void RunSingleInstance(Mutex instance)
        {
            bool ownsInstance = TryAcquire(instance);
            if (!ownsInstance)
            {
                ShowAlreadyRunning();
                return;
            }

            void ReleaseInstance()
            {
                if (!ownsInstance) return;
                instance.ReleaseMutex();
                ownsInstance = false;
            }

            try
            {
                RunApplication(ReleaseInstance, () => ownsInstance || (ownsInstance = TryAcquire(instance)));
            }
            finally
            {
                ReleaseInstance();
            }
        }

        private static bool TryAcquire(Mutex instance)
        {
            try { return instance.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }

        private static void ShowAlreadyRunning() =>
            MessageBox.Show("CourseGuard đang mở trên máy này. Hãy dùng cửa sổ hiện tại.",
                "CourseGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);

        private static void RunApplication(Action releaseInstance, Func<bool> acquireInstance)
        {
            AppEnvironment.LoadDotEnvIfExists();

            try
            {
                if (WindowsAppUpdate.TryUpdateAtStartup(AppEnvironment.GetOptional("COURSEGUARD_API_URL"), releaseInstance)
                    || !acquireInstance())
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
