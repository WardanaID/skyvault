using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SkyVault.App.Helpers;
using SkyVault.Core.Models;

namespace SkyVault.App.Controls;

public sealed class FootageCardEventArgs : EventArgs
{
    public FootageCardEventArgs(UIElement cardElement, UnifiedFootageItem item)
    {
        CardElement = cardElement;
        Item = item;
    }

    public UIElement CardElement { get; }
    public UnifiedFootageItem Item { get; }
}

public sealed partial class FootageCardControl : UserControl
{
    public static readonly DependencyProperty ItemProperty = DependencyProperty.Register(
        nameof(Item),
        typeof(UnifiedFootageItem),
        typeof(FootageCardControl),
        new PropertyMetadata(null, OnItemPropertyChanged));

    private bool _isCardLoaded;
    private UnifiedFootageItem? _lastLoadedItem;

    public event EventHandler<FootageCardEventArgs>? CardLoaded;
    public event EventHandler<FootageCardEventArgs>? CardPointerEntered;
    public event EventHandler<FootageCardEventArgs>? CardPointerExited;
    public event EventHandler<FootageCardEventArgs>? CardTapped;

    public UnifiedFootageItem? Item
    {
        get => (UnifiedFootageItem?)GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public FootageCardControl()
    {
        InitializeComponent();
    }

    private static void OnItemPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FootageCardControl control)
        {
            control.OnItemChanged();
        }
    }

    private void OnItemChanged()
    {
        if (CardBorder is not null)
        {
            CardBorder.Tag = Item;
        }

        if (Item is null)
        {
            _lastLoadedItem = null;
        }

        Bindings?.Update();
        RaiseCardLoadedIfNeeded();
    }

    private void OnCardBorderLoaded(object sender, RoutedEventArgs e)
    {
        _isCardLoaded = true;
        if (CardBorder is not null)
        {
            CardBorder.Tag = Item;
        }
        RaiseCardLoadedIfNeeded();
    }

    private void OnCardBorderUnloaded(object sender, RoutedEventArgs e)
    {
        _isCardLoaded = false;
        _lastLoadedItem = null;
    }

    private void RaiseCardLoadedIfNeeded()
    {
        if (_isCardLoaded &&
            CardBorder is not null &&
            Item is { } item &&
            !ReferenceEquals(_lastLoadedItem, item))
        {
            _lastLoadedItem = item;
            CardLoaded?.Invoke(this, new FootageCardEventArgs(CardBorder, item));
        }
    }

    private void OnCardBorderPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (Item is { } item)
        {
            CardPointerEntered?.Invoke(this, new FootageCardEventArgs(CardBorder, item));
        }
    }

    private void OnCardBorderPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (Item is { } item)
        {
            CardPointerExited?.Invoke(this, new FootageCardEventArgs(CardBorder, item));
        }
        else
        {
            CompositionMotionHelper.AnimateCardScale(CardBorder, 1.0f);
        }
    }

    private void OnCardBorderTapped(object sender, TappedRoutedEventArgs e)
    {
        if (Item is { } item)
        {
            CardTapped?.Invoke(this, new FootageCardEventArgs(CardBorder, item));
        }
    }

    private void OnCardCheckBoxTapped(object sender, TappedRoutedEventArgs e)
    {
        e.Handled = true;
    }
}
