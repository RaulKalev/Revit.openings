using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace RedeliAvad
{
    /// <summary>
    /// UI language. Estonian is the source language: every text in the plugin is written in Estonian and
    /// looked up here when English is selected. A text without a translation falls back to Estonian.
    /// XAML uses <see cref="TrExtension"/> ({local:Tr 'Eesti tekst'}), which updates live when the language changes;
    /// code uses <see cref="L.T"/> / <see cref="L.F"/>.
    /// </summary>
    public sealed class Loc : INotifyPropertyChanged
    {
        public static readonly Loc Instance = new Loc();

        public const string Estonian = "et";
        public const string English = "en";

        private string _lang = Estonian;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Raised after the language changed (code-built texts refresh themselves).</summary>
        public static event EventHandler LanguageChanged;

        /// <summary>"et" or "en".</summary>
        public string Lang
        {
            get => _lang;
            set
            {
                var v = value == English ? English : Estonian;
                if (v == _lang) return;
                _lang = v;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Lang)));
                LanguageChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool IsEnglish => _lang == English;

        public string Translate(string et)
        {
            if (string.IsNullOrEmpty(et) || _lang == Estonian) return et;
            string en;
            return LocStrings.En.TryGetValue(et, out en) ? en : et;
        }
    }

    /// <summary>Short helpers for code-behind texts.</summary>
    public static class L
    {
        /// <summary>Translates an Estonian UI text.</summary>
        public static string T(string et) => Loc.Instance.Translate(et);

        /// <summary>Translates an Estonian format string, then formats it.</summary>
        public static string F(string etFormat, params object[] args) =>
            string.Format(CultureInfo.CurrentCulture, Loc.Instance.Translate(etFormat), args);
    }

    /// <summary>Binding converter behind <see cref="TrExtension"/>: (language) → translated parameter.</summary>
    public sealed class TrConverter : IValueConverter
    {
        public static readonly TrConverter Instance = new TrConverter();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            Loc.Instance.Translate(parameter as string ?? "");

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// {local:Tr 'Avade haldur'} – a translated text that follows the language setting live.
    /// </summary>
    [MarkupExtensionReturnType(typeof(object))]
    public sealed class TrExtension : MarkupExtension
    {
        public TrExtension() { }
        public TrExtension(string text) { Text = text; }

        [ConstructorArgument("text")]
        public string Text { get; set; }

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            var binding = new Binding(nameof(Loc.Lang))
            {
                Source = Loc.Instance,
                Mode = BindingMode.OneWay,
                Converter = TrConverter.Instance,
                ConverterParameter = Text ?? ""
            };
            return binding.ProvideValue(serviceProvider);
        }
    }
}
