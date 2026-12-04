using System.ComponentModel;
using TechSupportBatchSubmitter.Core.Consultation;

namespace TechSupportBatchSubmitter.Wpf.Consultation;

internal sealed class ConsultationWorkItem(
    ConsultationWorkbookRow row, string? key, bool duplicate, ConsultationProgress? progress,
    string importId, bool ownsLegacyProgress) : INotifyPropertyChanged
{
    private bool _isChecked;
    private bool _canSelect;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value || (value && !_canSelect)) return;
            _isChecked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public bool CanSelect
    {
        get => _canSelect;
        set
        {
            if (_canSelect == value) return;
            _canSelect = value;
            if (!value) IsChecked = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanSelect)));
        }
    }

    public ConsultationWorkbookRow Row { get; } = row;
    public string? Key { get; } = key;
    public ConsultationProgress? Progress { get; private set; } = progress;
    public bool CanAct => Row.IsValid && !duplicate;
    public bool IsOtherBatch => Progress is { } recorded && (recorded.ImportId is { } id
        ? id != importId : !ownsLegacyProgress);
    public int RowNumber => Row.RowNumber;
    public ConsultationInput Input => Row.Input;
    public string ValidationText => duplicate ? "工单内容重复，请先核对 Excel。" : Row.ValidationText;
    public string? Number => Progress?.Number;
    public string WorkflowStatus => !CanAct ? "需核对" : IsOtherBatch ? "其他批次已有记录" : Progress?.State switch
    {
        ConsultationProgressState.CreateUnverified => "发起待核验",
        ConsultationProgressState.ReadyToHandle => "已转办 · 待办理",
        ConsultationProgressState.HandleUnverified => "办理待核验",
        ConsultationProgressState.Handled => "已办理",
        _ => "待发起"
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetProgress(ConsultationProgress progressValue)
    {
        Progress = progressValue;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Number)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOtherBatch)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WorkflowStatus)));
    }
}
