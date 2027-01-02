using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Medientagger.App;

/// <summary>
/// The hint inside an empty search field that types examples letter by letter ("Search, e.g. “beach”"), deletes them
/// and types the next. It shows only while the field is empty and has no focus; without movement (<see cref="Motion"/>)
/// it stands still on the first example. The template of the field shows <see cref="ShownProperty"/> while
/// <see cref="VisibleProperty"/> is true; screen readers get a fixed help text instead (set on the field).
/// </summary>
public static class TypingHint
{
    /// <summary>Time per letter.</summary>
    public static readonly TimeSpan Step = TimeSpan.FromMilliseconds(85);

    /// <summary>Steps a finished example stays before it is deleted, and an empty field before the next one.</summary>
    public const int HoldFull = 20;

    public const int HoldEmpty = 5;

    /// <summary>Where the typing stands: which example, how many letters, typing (+1) or deleting (-1), steps to wait.</summary>
    public readonly record struct State(int Example, int Letters, int Direction, int Wait)
    {
        public static State Start => new(0, 0, 1, 0);

        /// <summary>The state one step later.</summary>
        public State Next(IReadOnlyList<string> examples)
        {
            ArgumentNullException.ThrowIfNull(examples);
            if (examples.Count == 0)
            {
                return this;
            }
            if (Wait > 0)
            {
                return this with { Wait = Wait - 1 };
            }
            var length = examples[Example % examples.Count].Length;
            var letters = Letters + Direction;
            if (letters >= length)
            {
                return new State(Example, length, -1, HoldFull);
            }
            if (letters <= 0)
            {
                return new State((Example + 1) % examples.Count, 0, 1, HoldEmpty);
            }
            return this with { Letters = letters };
        }

        /// <summary>The letters typed so far.</summary>
        public string Text(IReadOnlyList<string> examples)
        {
            ArgumentNullException.ThrowIfNull(examples);
            return examples.Count == 0 ? "" : examples[Example % examples.Count][..Math.Min(Letters, examples[Example % examples.Count].Length)];
        }
    }

    /// <summary>The examples to type.</summary>
    public static readonly DependencyProperty ExamplesProperty = DependencyProperty.RegisterAttached(
        "Examples", typeof(IReadOnlyList<string>), typeof(TypingHint), new PropertyMetadata(null, OnExamplesChanged));

    /// <summary>The frame around an example, with {0} for it ("Search, e.g. “{0}”").</summary>
    public static readonly DependencyProperty FormatProperty = DependencyProperty.RegisterAttached(
        "Format", typeof(string), typeof(TypingHint), new PropertyMetadata("{0}", OnExamplesChanged));

    /// <summary>The hint as shown now (read by the field's template).</summary>
    public static readonly DependencyProperty ShownProperty = DependencyProperty.RegisterAttached(
        "Shown", typeof(string), typeof(TypingHint), new PropertyMetadata(""));

    /// <summary>Whether the hint shows: the field is empty and has no focus.</summary>
    public static readonly DependencyProperty VisibleProperty = DependencyProperty.RegisterAttached(
        "Visible", typeof(bool), typeof(TypingHint), new PropertyMetadata(false));

    private static readonly DependencyProperty RunnerProperty = DependencyProperty.RegisterAttached(
        "Runner", typeof(Runner), typeof(TypingHint), new PropertyMetadata(null));

    public static IReadOnlyList<string>? GetExamples(DependencyObject field) => (IReadOnlyList<string>?)field.GetValue(ExamplesProperty);

    public static void SetExamples(DependencyObject field, IReadOnlyList<string>? value) => field.SetValue(ExamplesProperty, value);

    public static string GetFormat(DependencyObject field) => (string)field.GetValue(FormatProperty);

    public static void SetFormat(DependencyObject field, string value) => field.SetValue(FormatProperty, value);

    public static string GetShown(DependencyObject field) => (string)field.GetValue(ShownProperty);

    public static bool GetVisible(DependencyObject field) => (bool)field.GetValue(VisibleProperty);

    private static void OnExamplesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox field)
        {
            return;
        }
        if (field.GetValue(RunnerProperty) is not Runner runner)
        {
            runner = new Runner(field);
            field.SetValue(RunnerProperty, runner);
        }
        runner.Restart();
    }

    /// <summary>Drives the hint of one field: a timer only while the hint shows and movement is allowed.</summary>
    private sealed class Runner
    {
        private readonly TextBox _field;
        private readonly DispatcherTimer _timer;
        private State _state = State.Start;

        public Runner(TextBox field)
        {
            _field = field;
            _timer = new DispatcherTimer(DispatcherPriority.Background, field.Dispatcher) { Interval = Step };
            _timer.Tick += (_, _) => Advance();
            field.TextChanged += (_, _) => Update();
            field.IsKeyboardFocusWithinChanged += (_, _) => Update();
            field.Unloaded += (_, _) => _timer.Stop();
            field.Loaded += (_, _) => Update();
        }

        public void Restart()
        {
            _state = State.Start;
            Update();
        }

        private IReadOnlyList<string> Examples => GetExamples(_field) ?? [];

        private void Update()
        {
            var visible = _field.Text.Length == 0 && !_field.IsKeyboardFocusWithin && Examples.Count > 0;
            _field.SetValue(VisibleProperty, visible);
            if (!visible || !Motion.Allowed)
            {
                _timer.Stop();
                Show(visible && !Motion.Allowed ? Examples[0] : _state.Text(Examples));
                return;
            }
            Show(_state.Text(Examples));
            if (!_timer.IsEnabled)
            {
                _timer.Start();
            }
        }

        private void Advance()
        {
            _state = _state.Next(Examples);
            Update();
        }

        private void Show(string typed) => _field.SetValue(ShownProperty, string.Format(System.Globalization.CultureInfo.CurrentCulture, GetFormat(_field), typed));
    }
}
