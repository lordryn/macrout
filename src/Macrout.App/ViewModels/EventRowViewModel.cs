using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Macrout.Core.Models;

namespace Macrout.App.ViewModels;

public sealed class EventRowViewModel : INotifyPropertyChanged
{
    private bool _isActiveExecution;
    private bool _isStartRow;

    public EventRowViewModel(
        int engineIndex,
        int lineNumber,
        MacroEvent model,
        Action<EventRowViewModel, int?, int?> onCoordinateEdited,
        Action onTimingEdited)
    {
        EngineIndex = engineIndex;
        LineNumber = lineNumber;
        Model = model;
        _onCoordinateEdited = onCoordinateEdited;
        _onTimingEdited = onTimingEdited;
    }

    private readonly Action<EventRowViewModel, int?, int?> _onCoordinateEdited;
    private readonly Action _onTimingEdited;

    public int EngineIndex { get; }

    public int LineNumber { get; }

    public MacroEvent Model { get; }

    public Guid EventId => Model.Id;

    public MacroEventKind Kind => Model.Kind;

    public bool IsFlag => Model is FlagEvent;

    public bool IsMouse => Model is MouseMacroEvent;

    public bool IsKey => Model is KeyMacroEvent;

    public bool IsWait => Model is WaitEvent;

    public bool IsRelease => Model.IsReleaseEvent;

    public bool CanEditTarget => Model is FlagEvent or MouseMacroEvent or KeyMacroEvent;

    public bool CanEditCoordinates => Model is MouseMacroEvent;

    public bool CanEditDelay => Model is not FlagEvent;

    public bool CanEditVariance => Model is MouseMacroEvent;

    public bool IsActiveExecution
    {
        get => _isActiveExecution;
        set
        {
            if (_isActiveExecution != value)
            {
                _isActiveExecution = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsStartRow
    {
        get => _isStartRow;
        set
        {
            if (_isStartRow != value)
            {
                _isStartRow = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LineDisplay));
            }
        }
    }

    public string LineDisplay => IsStartRow ? $"▶ {LineNumber}" : LineNumber.ToString(CultureInfo.InvariantCulture);

    public string TypeBadge => Model.DisplayType.ToUpperInvariant();

    public string ActionDisplay => Model.DisplayAction;

    public string TargetText
    {
        get => Model switch
        {
            FlagEvent flag => flag.Text,
            MouseMacroEvent mouse => mouse.Button,
            KeyMacroEvent key => key.KeyCode,
            WaitEvent => "Pause Timeline",
            _ => string.Empty
        };
        set
        {
            switch (Model)
            {
                case FlagEvent flag:
                    flag.Text = string.IsNullOrWhiteSpace(value) ? "--- SECTION ---" : value.Trim();
                    break;
                case MouseMacroEvent mouse:
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        mouse.Button = value.Trim().ToLowerInvariant();
                    }
                    break;
                case KeyMacroEvent key:
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        key.KeyCode = KeyMacroEvent.NormalizeKeyCode(value);
                    }
                    break;
            }
            OnPropertyChanged();
        }
    }

    public string XText
    {
        get => Model is MouseMacroEvent m ? m.X.ToString(CultureInfo.InvariantCulture) : "—";
        set
        {
            if (Model is MouseMacroEvent m &&
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                var intVal = (int)Math.Round(parsed);
                if (m.X != intVal)
                {
                    _onCoordinateEdited(this, intVal, null);
                    OnPropertyChanged();
                }
            }
        }
    }

    public string YText
    {
        get => Model is MouseMacroEvent m ? m.Y.ToString(CultureInfo.InvariantCulture) : "—";
        set
        {
            if (Model is MouseMacroEvent m &&
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                var intVal = (int)Math.Round(parsed);
                if (m.Y != intVal)
                {
                    _onCoordinateEdited(this, null, intVal);
                    OnPropertyChanged();
                }
            }
        }
    }

    public string DelayText
    {
        get => Model is FlagEvent ? "—" : Model.DelaySeconds.ToString("0.000", CultureInfo.InvariantCulture);
        set
        {
            if (Model is not FlagEvent &&
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                Model.DelaySeconds = Math.Max(0.0, parsed);
                OnPropertyChanged();
                _onTimingEdited();
            }
        }
    }

    public string VarianceText
    {
        get => Model is MouseMacroEvent m ? m.VariancePixels.ToString(CultureInfo.InvariantCulture) : "—";
        set
        {
            if (Model is MouseMacroEvent m &&
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                m.VariancePixels = Math.Max(0, (int)Math.Round(parsed));
                OnPropertyChanged();
            }
        }
    }

    public string DelayVarianceText
    {
        get => Model is FlagEvent ? "—" : Model.DelayVarianceSeconds.ToString("0.000", CultureInfo.InvariantCulture);
        set
        {
            if (Model is not FlagEvent &&
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                Model.DelayVarianceSeconds = Math.Max(0.0, parsed);
                OnPropertyChanged();
            }
        }
    }

    public void NotifyCoordinateRefresh()
    {
        OnPropertyChanged(nameof(XText));
        OnPropertyChanged(nameof(YText));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
