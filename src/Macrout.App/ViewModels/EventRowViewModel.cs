using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Macrout.Core.Models;

namespace Macrout.App.ViewModels;

public sealed class EventRowViewModel : INotifyPropertyChanged
{
    private bool _isActiveExecution;
    private bool _isStartRow;
    private double _delayBarWidth;
    private string _pairRoleGlyph = string.Empty;

    public EventRowViewModel(
        int engineIndex,
        int lineNumber,
        MacroEvent model,
        Action<EventRowViewModel, int?, int?> onCoordinateEdited,
        Action onTimingEdited,
        Action<string>? onBeforeMutate = null)
    {
        EngineIndex = engineIndex;
        LineNumber = lineNumber;
        Model = model;
        _onCoordinateEdited = onCoordinateEdited;
        _onTimingEdited = onTimingEdited;
        _onBeforeMutate = onBeforeMutate;
    }

    private readonly Action<EventRowViewModel, int?, int?> _onCoordinateEdited;
    private readonly Action _onTimingEdited;
    private readonly Action<string>? _onBeforeMutate;

    public double DelayBarWidth
    {
        get => _delayBarWidth;
        set
        {
            if (Math.Abs(_delayBarWidth - value) > 0.25)
            {
                _delayBarWidth = value;
                OnPropertyChanged();
            }
        }
    }

    public string PairRoleGlyph
    {
        get => _pairRoleGlyph;
        set
        {
            if (_pairRoleGlyph != value)
            {
                _pairRoleGlyph = value;
                OnPropertyChanged();
            }
        }
    }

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
                    var nextFlag = string.IsNullOrWhiteSpace(value) ? "--- SECTION ---" : value.Trim();
                    if (flag.Text != nextFlag)
                    {
                        _onBeforeMutate?.Invoke("Edit Flag Label");
                        flag.Text = nextFlag;
                    }
                    break;
                case MouseMacroEvent mouse:
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var nextBtn = value.Trim().ToLowerInvariant();
                        if (mouse.Button != nextBtn)
                        {
                            _onBeforeMutate?.Invoke("Edit Mouse Button");
                            mouse.Button = nextBtn;
                        }
                    }
                    break;
                case KeyMacroEvent key:
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        var nextKey = KeyMacroEvent.NormalizeKeyCode(value);
                        if (key.KeyCode != nextKey)
                        {
                            _onBeforeMutate?.Invoke("Edit Key Code");
                            key.KeyCode = nextKey;
                        }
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
                    _onBeforeMutate?.Invoke("Edit X Coordinate");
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
                    _onBeforeMutate?.Invoke("Edit Y Coordinate");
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
                var clamped = Math.Max(0.0, parsed);
                if (Math.Abs(Model.DelaySeconds - clamped) > 0.00001)
                {
                    _onBeforeMutate?.Invoke("Edit Delay");
                    Model.DelaySeconds = clamped;
                    OnPropertyChanged();
                    _onTimingEdited();
                }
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
                var clamped = Math.Max(0, (int)Math.Round(parsed));
                if (m.VariancePixels != clamped)
                {
                    _onBeforeMutate?.Invoke("Edit Position Jitter");
                    m.VariancePixels = clamped;
                    OnPropertyChanged();
                }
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
                var clamped = Math.Max(0.0, parsed);
                if (Math.Abs(Model.DelayVarianceSeconds - clamped) > 0.00001)
                {
                    _onBeforeMutate?.Invoke("Edit Time Jitter");
                    Model.DelayVarianceSeconds = clamped;
                    OnPropertyChanged();
                }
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
