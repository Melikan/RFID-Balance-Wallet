using System.Globalization;
using System.IO.Ports;
using System.Media;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Playland.Services;

namespace Playland;

public partial class MainWindow : Window
{
    private const int BlockCustomerName = 4;
    private const int BlockBalance = 5;
    private const int AuthBlock = 4;
    private const int MaxBalance = 65_000;

    private static readonly byte[] Sector1KeyA = { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6 };
    private static readonly int[] BaudRates = [9600, 19200, 38400, 57600, 115200];

    private readonly Sm130ProtocolService _reader = new();
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _snackbarTimer;

    private bool _isPolling;
    private bool _cardPresent;
    private string? _currentUid;
    private string _customerName = string.Empty;
    private int _currentBalance;
    private byte[]? _lastBalanceBlock;

    public MainWindow()
    {
        InitializeComponent();

        _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _pollTimer.Tick += PollTimer_Tick;

        _snackbarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _snackbarTimer.Tick += (_, _) =>
        {
            _snackbarTimer.Stop();
            SnackbarBorder.Visibility = Visibility.Collapsed;
        };

        _reader.Log += msg => Dispatcher.BeginInvoke(() => StatusText.Text = msg);

        Loaded += (_, _) =>
        {
            RefreshComPorts();
            InitBaudRates();
            SetCardWaitingUi();
        };

        Closed += (_, _) =>
        {
            _pollTimer.Stop();
            _reader.Dispose();
        };
    }

    #region UI Events

    private void SettingsToggleButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsPanel.Visibility = SettingsPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_reader.IsOpen)
        {
            _pollTimer.Stop();
            _reader.Close();
            ConnectButton.Content = "Bağlan";
            ConnectionStatusText.Text = "Bağlantı: Kapalı";
            SetCardWaitingUi();
            ShowSnackbar("Bağlantı kapatıldı.", SnackbarType.Info);
            return;
        }

        if (ComPortComboBox.SelectedItem is not string port)
        {
            ShowSnackbar("Lütfen bir COM portu seçin.", SnackbarType.Warning);
            return;
        }

        var baud = BaudRateComboBox.SelectedItem is int selectedBaud ? selectedBaud : 38400;

        ConnectButton.IsEnabled = false;
        try
        {
            _reader.Open(port, baud);
            var ok = await _reader.TestConnectionAsync();

            if (!ok)
            {
                _reader.Close();
                var autoBaud = await TryAutoDetectBaudAsync(port);
                if (autoBaud is null)
                {
                    ShowSnackbar("Okuyucüden yanıt alınamadı. COM port ve baud hızını kontrol edin.", SnackbarType.Error);
                    ConnectionStatusText.Text = "Bağlantı: Hata";
                    return;
                }

                baud = autoBaud.Value;
                BaudRateComboBox.SelectedItem = baud;
                _reader.Open(port, baud);
                ok = await _reader.TestConnectionAsync();
                if (!ok)
                {
                    _reader.Close();
                    ShowSnackbar("Okuyucü bağlantısı kurulamadı.", SnackbarType.Error);
                    return;
                }
            }

            ConnectButton.Content = "Kes";
            ConnectionStatusText.Text = $"Bağlantı: {port} @ {baud}";
            ShowSnackbar($"{port} ({baud}) bağlantısı kuruldu.", SnackbarType.Success);
            _pollTimer.Start();
        }
        catch (Exception ex)
        {
            ShowSnackbar($"Bağlantı hatası: {ex.Message}", SnackbarType.Error);
            ConnectionStatusText.Text = "Bağlantı: Hata";
        }
        finally
        {
            ConnectButton.IsEnabled = true;
        }
    }

    private async Task<int?> TryAutoDetectBaudAsync(string port)
    {
        foreach (var baud in BaudRates)
        {
            try
            {
                _reader.Open(port, baud);
                if (await _reader.TestConnectionAsync())
                    return baud;
                _reader.Close();
            }
            catch
            {
                try { _reader.Close(); } catch { /* ignore */ }
            }
        }

        return null;
    }

    private void QuickLoad100Button_Click(object sender, RoutedEventArgs e) =>
        ProcessLoadAsync(100);

    private void QuickLoad500Button_Click(object sender, RoutedEventArgs e) =>
        ProcessLoadAsync(500);

    private void LoadButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseAmount(LoadAmountTextBox.Text, out var amount))
        {
            ShowSnackbar("Geçerli bir yükleme tutarı girin.", SnackbarType.Warning);
            return;
        }

        ProcessLoadAsync(amount);
    }

    private void BumperCarsButton_Click(object sender, RoutedEventArgs e) =>
        ProcessSpendAsync(100);

    private void CarouselButton_Click(object sender, RoutedEventArgs e) =>
        ProcessSpendAsync(50);

    private void HauntedHouseButton_Click(object sender, RoutedEventArgs e) =>
        ProcessSpendAsync(150);

    private void SpendButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseAmount(SpendAmountTextBox.Text, out var amount))
        {
            ShowSnackbar("Geçerli bir harcama tutarı girin.", SnackbarType.Warning);
            return;
        }

        ProcessSpendAsync(amount);
    }

    private async void RegisterButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_cardPresent)
        {
            ShowSnackbar("Önce geçerli bir kart okutun.", SnackbarType.Warning);
            return;
        }

        var name = RegisterNameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowSnackbar("Kayıt için bir ad girin.", SnackbarType.Warning);
            return;
        }

        if (name.Length > 16)
            name = name[..16];

        SetTransactionButtonsEnabled(false);
        try
        {
            if (!await EnsureCardSelectedAsync())
                return;

            if (!await AuthenticateSectorAsync())
            {
                ShowSnackbar("Geçersiz Kart!", SnackbarType.Error);
                return;
            }

            var block = Sm130ProtocolService.EncodeAsciiName(name);
            var ok = await _reader.WriteBlockAsync(BlockCustomerName, block);
            if (!ok)
            {
                ShowSnackbar("İsim yazılamadı. Kartı tekrar okutun.", SnackbarType.Error);
                return;
            }

            _customerName = name;
            UpdateCustomerUi();
            ShowSnackbar($"Müşteri kaydedildi: {name}", SnackbarType.Success);
            PlaySuccessSound();
        }
        catch (Exception ex)
        {
            ShowSnackbar($"Kayıt hatası: {ex.Message}", SnackbarType.Error);
        }
        finally
        {
            SetTransactionButtonsEnabled(true);
        }
    }

    #endregion

    #region Kart Polling

    private async void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (!_reader.IsOpen || _isPolling)
            return;

        _isPolling = true;
        try
        {
            var select = await _reader.SelectTagAsync();

            if (!string.IsNullOrEmpty(select.ErrorMessage))
            {
                if (_cardPresent)
                    SetCardWaitingUi();
                return;
            }

            if (!select.HasTag)
            {
                if (_cardPresent)
                    SetCardWaitingUi();
                return;
            }

            var uid = Sm130ProtocolService.FormatUid(select.Uid);
            CardUidText.Text = uid;

            if (_cardPresent && uid == _currentUid)
                return;

            await ReadCardAsync(uid);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Okuma hatası: {ex.Message}";
        }
        finally
        {
            _isPolling = false;
        }
    }

    private async Task ReadCardAsync(string uid)
    {
        _currentUid = uid;
        CardUidText.Text = uid;

        if (!await AuthenticateSectorAsync())
        {
            _cardPresent = false;
            CustomerNameText.Text = "Geçersiz Kart";
            BalanceText.Text = "—";
            ShowSnackbar("Geçersiz Kart — Sektör 1 anahtarı eşleşmiyor.", SnackbarType.Error);
            return;
        }

        var nameBlock = await _reader.ReadBlockAsync(BlockCustomerName);
        var balanceBlock = await _reader.ReadBlockAsync(BlockBalance);

        if (nameBlock is null || balanceBlock is null)
        {
            ShowSnackbar("Kart verisi okunamadı. Kartı sabit tutun.", SnackbarType.Error);
            return;
        }

        _cardPresent = true;
        _customerName = Sm130ProtocolService.DecodeAsciiName(nameBlock);
        if (string.IsNullOrWhiteSpace(_customerName))
            _customerName = "İsimsiz Müşteri";

        _lastBalanceBlock = balanceBlock;
        _currentBalance = Sm130ProtocolService.ReadBalance(balanceBlock);
        if (_currentBalance < 0 || _currentBalance > MaxBalance)
            _currentBalance = 0;

        UpdateCustomerUi();
        ShowSnackbar("Kart okundu.", SnackbarType.Success);
        PlaySuccessSound();
    }

    private async Task<bool> EnsureCardSelectedAsync()
    {
        var select = await _reader.SelectTagAsync();
        if (!select.HasTag)
        {
            ShowSnackbar("Kart alanında değil.", SnackbarType.Warning);
            SetCardWaitingUi();
            return false;
        }

        _currentUid = Sm130ProtocolService.FormatUid(select.Uid);
        CardUidText.Text = _currentUid;
        return true;
    }

    private async Task<bool> AuthenticateSectorAsync()
    {
        return await _reader.AuthenticateBlockAsync(AuthBlock, Sm130ProtocolService.KeyTypeA, Sector1KeyA);
    }

    #endregion

    #region İşlemler

    private async void ProcessLoadAsync(int amount)
    {
        if (!ValidateTransactionPreconditions(amount))
            return;

        if (_currentBalance + amount > MaxBalance)
        {
            ShowSnackbar("Maksimum limit 65.000 TL olabilir!", SnackbarType.Warning);
            return;
        }

        await ApplyBalanceChangeAsync(_currentBalance + amount, "Başarıyla Yüklendi!");
    }

    private async void ProcessSpendAsync(int amount)
    {
        if (!ValidateTransactionPreconditions(amount))
            return;

        if (_currentBalance - amount < 0)
        {
            ShowSnackbar("Bakiye Yetersiz!", SnackbarType.Error);
            return;
        }

        await ApplyBalanceChangeAsync(_currentBalance - amount, "Ödeme başarılı!");
    }

    private bool ValidateTransactionPreconditions(int amount)
    {
        if (!_reader.IsOpen)
        {
            ShowSnackbar("Okuyucuya bağlı değilsiniz.", SnackbarType.Warning);
            return false;
        }

        if (!_cardPresent)
        {
            ShowSnackbar("Önce geçerli bir kart okutun.", SnackbarType.Warning);
            return false;
        }

        if (amount <= 0)
        {
            ShowSnackbar("Tutar sıfırdan büyük olmalıdır.", SnackbarType.Warning);
            return false;
        }

        return true;
    }

    private async Task ApplyBalanceChangeAsync(int newBalance, string successMessage)
    {
        SetTransactionButtonsEnabled(false);
        try
        {
            if (!await EnsureCardSelectedAsync())
                return;

            if (!await AuthenticateSectorAsync())
            {
                ShowSnackbar("Geçersiz Kart!", SnackbarType.Error);
                return;
            }

            var balanceBlock = await _reader.ReadBlockAsync(BlockBalance);
            var blockToWrite = Sm130ProtocolService.BuildBalanceBlock(newBalance, balanceBlock ?? _lastBalanceBlock);

            var ok = await _reader.WriteBlockAsync(BlockBalance, blockToWrite);
            if (!ok)
            {
                ShowSnackbar("Bakiye yazılamadı. Kartı sabit tutun.", SnackbarType.Error);
                return;
            }

            _currentBalance = newBalance;
            _lastBalanceBlock = blockToWrite;
            BalanceText.Text = FormatBalance(_currentBalance);
            ShowSnackbar(successMessage, SnackbarType.Success);
            PlaySuccessSound();
        }
        catch (Exception ex)
        {
            ShowSnackbar($"İşlem hatası: {ex.Message}", SnackbarType.Error);
        }
        finally
        {
            SetTransactionButtonsEnabled(true);
        }
    }

    #endregion

    #region UI Helpers

    private void RefreshComPorts()
    {
        ComPortComboBox.Items.Clear();
        foreach (var port in SerialPort.GetPortNames().OrderBy(p => p))
            ComPortComboBox.Items.Add(port);

        if (ComPortComboBox.Items.Count > 0)
            ComPortComboBox.SelectedIndex = 0;
    }

    private void InitBaudRates()
    {
        BaudRateComboBox.Items.Clear();
        foreach (var baud in BaudRates)
            BaudRateComboBox.Items.Add(baud);

        var defaultIndex = Array.IndexOf(BaudRates, 38400);
        BaudRateComboBox.SelectedIndex = defaultIndex >= 0 ? defaultIndex : 0;
    }

    private void SetCardWaitingUi()
    {
        _cardPresent = false;
        _currentUid = null;
        _customerName = string.Empty;
        _currentBalance = 0;
        _lastBalanceBlock = null;

        CardUidText.Text = "—";
        CustomerNameText.Text = "Kart Bekleniyor...";
        BalanceText.Text = "—";
    }

    private void UpdateCustomerUi()
    {
        CardUidText.Text = _currentUid ?? "—";
        CustomerNameText.Text = _customerName;
        BalanceText.Text = FormatBalance(_currentBalance);
    }

    private static string FormatBalance(int balance) =>
        $"{balance:N0} TL";

    private static bool TryParseAmount(string? text, out int amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var normalized = text.Trim().Replace(",", ".", StringComparison.Ordinal);
        if (!decimal.TryParse(normalized, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            return false;

        if (value <= 0 || value != Math.Floor(value))
            return false;

        amount = (int)value;
        return true;
    }

    private void SetTransactionButtonsEnabled(bool enabled)
    {
        QuickLoad100Button.IsEnabled = enabled;
        QuickLoad500Button.IsEnabled = enabled;
        LoadButton.IsEnabled = enabled;
        SpendButton.IsEnabled = enabled;
        BumperCarsButton.IsEnabled = enabled;
        CarouselButton.IsEnabled = enabled;
        HauntedHouseButton.IsEnabled = enabled;
        RegisterButton.IsEnabled = enabled;
    }

    private enum SnackbarType { Info, Success, Warning, Error }

    private void ShowSnackbar(string message, SnackbarType type)
    {
        SnackbarText.Text = message;
        SnackbarBorder.BorderBrush = type switch
        {
            SnackbarType.Success => new SolidColorBrush(Color.FromRgb(0x2D, 0xD4, 0xBF)),
            SnackbarType.Warning => new SolidColorBrush(Color.FromRgb(0xFF, 0xD7, 0x00)),
            SnackbarType.Error => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            _ => new SolidColorBrush(Color.FromRgb(0xA5, 0xB4, 0xFC))
        };

        SnackbarBorder.Visibility = Visibility.Visible;
        _snackbarTimer.Stop();
        _snackbarTimer.Start();
    }

    private static void PlaySuccessSound()
    {
        try
        {
            SystemSounds.Asterisk.Play();
        }
        catch
        {
            // Ses çalınamazsa sessizce devam et.
        }
    }

    #endregion
}
