namespace Aperture.App.ViewModels;

public sealed record MoveChoice(string Path, string Label);

public sealed record MoveToChoice(TileVm Tile, string Path);
