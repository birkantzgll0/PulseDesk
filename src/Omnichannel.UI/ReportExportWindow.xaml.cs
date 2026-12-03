using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Omnichannel.Application;

namespace Omnichannel.UI;

public partial class ReportExportWindow : Window
{
    private const string DateFormat = "dd.MM.yyyy";
    private readonly IExportService _exports;
    private bool _exporting;

    public ReportExportWindow(IExportService exports)
    {
        _exports = exports;
        InitializeComponent();
        var today = DateOnly.FromDateTime(DateTime.Today);
        StartDate.Text = new DateOnly(today.Year, today.Month, 1).ToString(DateFormat, SalesDisplay.Culture);
        EndDate.Text = today.ToString(DateFormat, SalesDisplay.Culture);
    }

    public ExportResult? Result { get; private set; }

    private async void SaveReport(object sender, RoutedEventArgs e)
    {
        if (_exporting)
            return;

        if (!DateOnly.TryParseExact(StartDate.Text.Trim(), DateFormat, SalesDisplay.Culture, DateTimeStyles.None, out var from)
            || !DateOnly.TryParseExact(EndDate.Text.Trim(), DateFormat, SalesDisplay.Culture, DateTimeStyles.None, out var through)
            || through < from || through == DateOnly.MaxValue)
        {
            Status.Text = "Başlangıç ve bitiş tarihlerini GG.AA.YYYY biçiminde ve doğru sırada girin.";
            return;
        }

        var file = new SaveFileDialog
        {
            Title = "Stok ve satış raporunu kaydet", Filter = "CSV dosyası (*.csv)|*.csv",
            DefaultExt = ".csv", AddExtension = true, OverwritePrompt = true,
            FileName = "stok-ve-satis-" + through.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".csv"
        };
        if (file.ShowDialog(this) != true)
            return;

        _exporting = true;
        SaveButton.IsEnabled = StartDate.IsEnabled = EndDate.IsEnabled = false;
        try
        {
            Result = await _exports.ExportAsync(file.FileName, from, through);
        }
        catch (LocalStorageException)
        {
            Status.Text = "Şifreli satış deposuna erişilemedi.";
        }
        catch (ArgumentException)
        {
            Status.Text = "Tarih aralığını ve CSV uzantısını kontrol edin.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = "CSV kaydedilemedi. Yazılabilir bir klasör seçin.";
        }
        finally
        {
            _exporting = false;
            SaveButton.IsEnabled = StartDate.IsEnabled = EndDate.IsEnabled = true;
        }
        if (Result is not null)
            DialogResult = true;
    }

    private void PreventCloseWhileExporting(object? sender, CancelEventArgs e) => e.Cancel = _exporting;
}
