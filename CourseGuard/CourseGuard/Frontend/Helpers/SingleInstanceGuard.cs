using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace CourseGuard.Frontend.Helpers
{
    internal sealed class SingleInstanceGuard : IDisposable
    {
        private const string MutexName = @"Local\CourseGuard_SingleInstance_Mutex_v1";
        private const string ActivateEventName = @"Local\CourseGuard_Activate_Event_v1";
        private const int ASFW_ANY = -1;
        private const int SW_SHOW = 5;
        private const int SW_RESTORE = 9;

        private readonly Mutex _mutex;
        private readonly EventWaitHandle _activateEvent;
        private readonly ManualResetEventSlim _stopEvent = new(false);
        private Thread? _listenerThread;
        private int _disposed;

        private SingleInstanceGuard(Mutex mutex, EventWaitHandle activateEvent)
        {
            _mutex = mutex;
            _activateEvent = activateEvent;
        }

        [DllImport("user32.dll")]
        private static extern int AllowSetForegroundWindow(int dwProcessId);

        [DllImport("user32.dll")]
        private static extern int ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern int SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int IsIconic(IntPtr hWnd);

        public static SingleInstanceGuard? TryAcquire()
        {
            var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return null;
            }

            try
            {
                var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
                return new SingleInstanceGuard(mutex, activateEvent);
            }
            catch
            {
                try { mutex.ReleaseMutex(); } catch { }
                mutex.Dispose();
                throw;
            }
        }

        public static void SignalExistingInstance()
        {
            try { AllowSetForegroundWindow(ASFW_ANY); } catch { }

            try
            {
                using var activateEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                activateEvent.Set();
            }
            catch
            {
            }
        }

        public void StartActivationListener()
        {
            if (_listenerThread != null || Volatile.Read(ref _disposed) == 1)
                return;

            _listenerThread = new Thread(ListenForActivation)
            {
                IsBackground = true,
                Name = "CourseGuard.SingleInstanceListener"
            };
            _listenerThread.Start();
        }

        private void ListenForActivation()
        {
            var handles = new WaitHandle[] { _activateEvent, _stopEvent.WaitHandle };
            while (Volatile.Read(ref _disposed) == 0)
            {
                int signaled;
                try
                {
                    signaled = WaitHandle.WaitAny(handles);
                }
                catch
                {
                    break;
                }

                if (signaled != 0 || Volatile.Read(ref _disposed) == 1)
                    break;

                ActivateOpenForm();
            }
        }

        private static void ActivateOpenForm()
        {
            try
            {
                Form? target = null;
                foreach (Form form in Application.OpenForms)
                {
                    if (form != null && !form.IsDisposed && form.Visible)
                        target = form;
                }

                if (target == null)
                {
                    foreach (Form form in Application.OpenForms)
                    {
                        if (form != null && !form.IsDisposed)
                        {
                            target = form;
                            break;
                        }
                    }
                }

                if (target == null || target.IsDisposed)
                    return;

                if (target.InvokeRequired)
                {
                    target.BeginInvoke(new MethodInvoker(() => BringFormToForeground(target)));
                }
                else
                {
                    BringFormToForeground(target);
                }
            }
            catch
            {
            }
        }

        private static void BringFormToForeground(Form form)
        {
            if (form.IsDisposed)
                return;

            try
            {
                if (!form.Visible)
                    form.Show();

                IntPtr handle = form.Handle;
                if (IsIconic(handle) != 0 || form.WindowState == FormWindowState.Minimized)
                {
                    ShowWindow(handle, SW_RESTORE);
                    form.WindowState = FormWindowState.Normal;
                }
                else
                {
                    ShowWindow(handle, SW_SHOW);
                }

                bool wasTopMost = form.TopMost;
                if (!wasTopMost)
                {
                    form.TopMost = true;
                    form.TopMost = false;
                }

                SetForegroundWindow(handle);
                form.BringToFront();
                form.Activate();
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { _stopEvent.Set(); } catch { }
            try { _activateEvent.Set(); } catch { }
            try { _listenerThread?.Join(500); } catch { }
            try { _activateEvent.Dispose(); } catch { }
            try { _stopEvent.Dispose(); } catch { }
            try { _mutex.ReleaseMutex(); } catch { }
            try { _mutex.Dispose(); } catch { }
        }
    }
}
