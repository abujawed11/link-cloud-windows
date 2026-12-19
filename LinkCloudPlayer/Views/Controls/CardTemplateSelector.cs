using System.Windows;
using System.Windows.Controls;
using LinkCloudPlayer.Models;

namespace LinkCloudPlayer.Views.Controls;

/// <summary>The library grid holds both single videos and shows: one template each.</summary>
public sealed class CardTemplateSelector : DataTemplateSelector
{
    public DataTemplate? FileTemplate { get; set; }
    public DataTemplate? SeriesTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) =>
        item is SeriesCard ? SeriesTemplate : FileTemplate;
}
