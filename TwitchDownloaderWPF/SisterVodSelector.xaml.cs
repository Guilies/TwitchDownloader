using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using TwitchDownloaderCore.Models;
using TwitchDownloaderCore.Services;
using TwitchDownloaderCore.TwitchObjects.Gql;
using TwitchDownloaderWPF.Properties;
using TwitchDownloaderWPF.Services;

namespace TwitchDownloaderWPF
{
    public partial class SisterVodSelector : UserControl
    {
        private CancellationTokenSource _searchCancellation;
        private long _videoId;
        private VideoInfo _video;
        private bool _searchCompleted;
        private int _generation;
        private List<Selection> _items = new();

        public event EventHandler StateChanged;
        public bool IsBusy { get; private set; }
        public bool CanProceed => CheckEnabled.IsChecked != true || (_searchCompleted && !IsBusy);
        public SisterVod[] SelectedVods => CheckEnabled.IsChecked == true
            ? _items.Where(item => item.IsIncluded).Select(item => item.Video).ToArray()
            : Array.Empty<SisterVod>();

        public SisterVodSelector() => InitializeComponent();

        public void Reset()
        {
            _generation++;
            _searchCancellation?.Cancel();
            _video = null;
            _videoId = 0;
            _searchCompleted = false;
            _items.Clear();
            VodItems.ItemsSource = null;
            IsBusy = false;
            SearchButton.IsEnabled = true;
            StatusText.Text = "Get VOD info to check for related streams.";
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public async Task SetVideoAsync(long videoId, VideoInfo video)
        {
            Reset();
            _videoId = videoId;
            _video = video;
            if (CheckEnabled.IsChecked == true)
                await SearchAsync();
        }

        private async void CheckEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (ResultsPane == null)
                return;
            ResultsPane.Visibility = CheckEnabled.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            if (CheckEnabled.IsChecked == true)
                await SearchAsync();
            else
            {
                _generation++;
                _searchCancellation?.Cancel();
                IsBusy = false;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        private async void SearchButton_Click(object sender, RoutedEventArgs e) => await SearchAsync();

        private async Task SearchAsync()
        {
            if (_video == null)
            {
                StatusText.Text = "Get VOD info to check for related streams.";
                return;
            }
            _searchCancellation?.Cancel();
            using var cancellation = new CancellationTokenSource();
            _searchCancellation = cancellation;
            int generation = ++_generation;
            IsBusy = true;
            _searchCompleted = false;
            SearchButton.IsEnabled = false;
            _items = new();
            VodItems.ItemsSource = null;
            StatusText.Text = "Checking this streamer's archives…";
            StateChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                var videos = await SisterVodDetector.FindAsync(_videoId, _video, cancellation.Token);
                if (generation != _generation)
                    return;
                _items = videos.Select(video => new Selection(video)).ToList();
                foreach (var item in _items)
                    item.PropertyChanged += (_, _) =>
                    {
                        UpdateSummary();
                        StateChanged?.Invoke(this, EventArgs.Empty);
                    };
                VodItems.ItemsSource = _items;
                _searchCompleted = true;
                UpdateSummary();
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                if (generation == _generation)
                    StatusText.Text = "Sister VOD check canceled. Check again or turn off detection to continue.";
            }
            catch (Exception ex)
            {
                if (generation == _generation)
                    StatusText.Text = $"Could not check sister VODs: {ex.Message} Check again or turn off detection to continue.";
            }
            finally
            {
                if (ReferenceEquals(_searchCancellation, cancellation))
                    _searchCancellation = null;
                if (generation == _generation)
                {
                    IsBusy = false;
                    SearchButton.IsEnabled = true;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private void UpdateSummary()
        {
            var duration = TimeSpan.FromSeconds((_video?.lengthSeconds ?? 0) + _items.Where(item => item.IsIncluded).Sum(item => (double)item.Video.LengthSeconds));
            StatusText.Text = _items.Count == 0 ? "No sister VODs found."
                : $"Detected {_items.Count} sister VOD(s); {_items.Count(item => item.IsIncluded)} selected. Total before trimming: {duration:c}.";
        }

        private void Control_Unloaded(object sender, RoutedEventArgs e) => _searchCancellation?.Cancel();

        private sealed class Selection : INotifyPropertyChanged
        {
            public SisterVod Video { get; }
            public string Title => Video.Title;
            public string StreamedAt { get; }
            public string Duration => $"VOD {Video.Id} · {TimeSpan.FromSeconds(Video.LengthSeconds):c}";
            public BitmapImage Thumbnail { get; }
            private bool _isIncluded = true;
            public bool IsIncluded
            {
                get => _isIncluded;
                set
                {
                    if (_isIncluded == value) return;
                    _isIncluded = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIncluded)));
                }
            }
            public event PropertyChangedEventHandler PropertyChanged;
            public Selection(SisterVod video)
            {
                Video = video;
                var time = Settings.Default.UTCVideoTime ? video.CreatedAt : video.CreatedAt.ToLocalTime();
                StreamedAt = time.ToString("g", CultureInfo.CurrentCulture) + (Settings.Default.UTCVideoTime ? " UTC" : " local");
                ThumbnailService.TryGetThumb(video.ThumbnailUrl, out var thumbnail);
                Thumbnail = thumbnail;
            }
        }
    }
}
