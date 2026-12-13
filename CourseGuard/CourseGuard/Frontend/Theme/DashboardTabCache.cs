using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

namespace CourseGuard.Frontend.Theme
{
    /// <summary>
    /// Caches dashboard tab UserControls across navigations, cancels stale navigation tokens,
    /// and defers offscreen theme repainting until a hidden tab becomes active again.
    /// </summary>
    internal sealed class DashboardTabCache : IDisposable
    {
        private readonly Control _host;
        private readonly Dictionary<string, UserControl> _cachedPages = new(StringComparer.Ordinal);
        private readonly Dictionary<UserControl, int> _appliedThemeGeneration = new();
        private CancellationTokenSource? _navigationCts;
        private int _themeGeneration;

        public DashboardTabCache(Control host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public CancellationToken BeginNavigationToken()
        {
            _navigationCts?.Cancel();
            _navigationCts?.Dispose();
            _navigationCts = new CancellationTokenSource();
            return _navigationCts.Token;
        }

        public UserControl ShowCachedPage(string pageKey, Func<UserControl> factory, Action<UserControl>? onCreated = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pageKey);
            ArgumentNullException.ThrowIfNull(factory);

            _ = BeginNavigationToken();

            if (!_cachedPages.TryGetValue(pageKey, out UserControl? page) || page.IsDisposed)
            {
                page = factory();
                page.Dock = DockStyle.Fill;
                _cachedPages[pageKey] = page;
                onCreated?.Invoke(page);
            }

            AppColors.ExecuteWithFrozenRedraw(_host, () =>
            {
                DisposeTransientChildrenExcept(page);
                HideOtherCachedPages(page);

                if (page.Parent != _host)
                {
                    _host.Controls.Add(page);
                }

                page.BackColor = AppColors.BgBase;
                if (!_appliedThemeGeneration.TryGetValue(page, out int gen) || gen != _themeGeneration)
                {
                    AppColors.ApplyTheme(page);
                    _appliedThemeGeneration[page] = _themeGeneration;
                }

                page.Visible = true;
                page.BringToFront();
            });

            return page;
        }

        public void ShowTransientPage(UserControl page)
        {
            ArgumentNullException.ThrowIfNull(page);
            _ = BeginNavigationToken();

            AppColors.ExecuteWithFrozenRedraw(_host, () =>
            {
                DisposeTransientChildrenExcept(page);
                HideOtherCachedPages(page);

                page.Dock = DockStyle.Fill;
                page.BackColor = AppColors.BgBase;
                if (page.Parent != _host)
                {
                    _host.Controls.Add(page);
                }

                AppColors.ApplyTheme(page);
                page.Visible = true;
                page.BringToFront();
            });
        }

        public void InvalidatePage(string pageKey)
        {
            if (!_cachedPages.Remove(pageKey, out UserControl? oldPage))
                return;

            _appliedThemeGeneration.Remove(oldPage);
            if (!oldPage.IsDisposed)
            {
                if (oldPage.Parent == _host)
                {
                    _host.Controls.Remove(oldPage);
                }
                oldPage.Dispose();
            }
        }

        public void OnThemeToggled()
        {
            _themeGeneration++;
            foreach (Control child in _host.Controls)
            {
                if (child is UserControl uc && uc.Visible && !uc.IsDisposed)
                {
                    _appliedThemeGeneration[uc] = _themeGeneration;
                }
            }
        }

        public void Dispose()
        {
            _navigationCts?.Cancel();
            _navigationCts?.Dispose();
            _navigationCts = null;

            foreach (UserControl page in _cachedPages.Values)
            {
                if (!page.IsDisposed)
                    page.Dispose();
            }
            _cachedPages.Clear();
            _appliedThemeGeneration.Clear();
        }

        private void HideOtherCachedPages(UserControl activePage)
        {
            foreach (UserControl cached in _cachedPages.Values)
            {
                if (!ReferenceEquals(cached, activePage) && !cached.IsDisposed && cached.Visible)
                {
                    cached.Visible = false;
                }
            }
        }

        private void DisposeTransientChildrenExcept(UserControl keepPage)
        {
            var cachedSet = new HashSet<Control>(_cachedPages.Values);
            for (int i = _host.Controls.Count - 1; i >= 0; i--)
            {
                Control ctrl = _host.Controls[i];
                if (ReferenceEquals(ctrl, keepPage) || cachedSet.Contains(ctrl))
                    continue;

                _host.Controls.RemoveAt(i);
                if (!ctrl.IsDisposed)
                    ctrl.Dispose();
            }
        }
    }
}
