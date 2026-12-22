using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MouseLens.App.Infrastructure;

/// <summary>Stateless converters exposed as singletons ({x:Static ui:Converters.Visible}).</summary>
public static class Converters
{
    public static readonly IValueConverter Visible = new BoolConverter(v => v ? Visibility.Visible : Visibility.Collapsed);
    public static readonly IValueConverter Collapsed = new BoolConverter(v => v ? Visibility.Collapsed : Visibility.Visible);
    public static readonly IValueConverter Not = new BoolConverter(v => !v, back: true);
    public static readonly IValueConverter VisibleIfText = new FuncConverter(v =>
        v is string s && s.Length > 0 ? Visibility.Visible : Visibility.Collapsed);

    private sealed class BoolConverter : IValueConverter
    {
        private readonly Func<bool, object> _f;
        private readonly bool _back;

        public BoolConverter(Func<bool, object> f, bool back = false)
        {
            _f = f;
            _back = back;
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            _f(value is true);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            _back ? _f(value is true) : Binding.DoNothing;
    }

    private sealed class FuncConverter : IValueConverter
    {
        private readonly Func<object?, object> _f;
        public FuncConverter(Func<object?, object> f) => _f = f;
        public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) => _f(value);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
