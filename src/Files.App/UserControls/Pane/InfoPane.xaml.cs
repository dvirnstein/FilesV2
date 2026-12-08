// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using System.Numerics;
using Windows.UI.ViewManagement;
using WinRT;

namespace Files.App.UserControls
{
	public enum PreviewPanePositions : ushort
	{
		None,
		Right,
		Bottom,
	}

	public sealed partial class InfoPane : UserControl
	{
		public PreviewPanePositions Position { get; private set; } = PreviewPanePositions.None;

		private readonly IInfoPaneSettingsService PaneSettingsService;

		private readonly ICommandManager Commands;

		private IContentPageContext contentPageContext { get; } = Ioc.Default.GetRequiredService<IContentPageContext>();

		public InfoPaneViewModel ViewModel { get; private set; }

		private ObservableContext Context { get; } = new();

		public InfoPane()
		{
			InitializeComponent();
			PaneSettingsService = Ioc.Default.GetRequiredService<IInfoPaneSettingsService>();
			Commands = Ioc.Default.GetRequiredService<ICommandManager>();
			ViewModel = Ioc.Default.GetRequiredService<InfoPaneViewModel>();
		}

		public void UpdatePosition(double panelWidth, double panelHeight)
		{
			if (panelWidth > 700)
			{
				Position = PreviewPanePositions.Right;
				(MinWidth, MinHeight) = (150, 0);
				VisualStateManager.GoToState(this, "Vertical", true);
			}
			else
			{
				Position = PreviewPanePositions.Bottom;
				(MinWidth, MinHeight) = (0, 140);
				VisualStateManager.GoToState(this, "Horizontal", true);
			}
		}

		private void Root_Unloaded(object sender, RoutedEventArgs e)
		{
			ViewModel.UnloadPreview();
			PreviewControlPresenter.Content = null;
			Bindings.StopTracking();
		}

		// Plays a subtle fade-and-slide entrance when the pane appears, sliding in from whichever
		// edge it's docked to. Instant otherwise. Respects the OS "show animations" setting, like
		// the pane drop indicator in ShellPanesPage.
		private void Root_Loaded(object sender, RoutedEventArgs e)
		{
			if (!new UISettings().AnimationsEnabled)
				return;

			// Animate Translation rather than Offset, which XAML layout owns and would overwrite.
			ElementCompositionPreview.SetIsTranslationEnabled(this, true);
			var visual = ElementCompositionPreview.GetElementVisual(this);
			var compositor = visual.Compositor;

			var offset = Position == PreviewPanePositions.Bottom
				? new Vector3(0f, 24f, 0f)
				: new Vector3(24f, 0f, 0f);

			visual.Opacity = 0f;
			visual.Properties.InsertVector3("Translation", offset);

			var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));

			var fade = compositor.CreateScalarKeyFrameAnimation();
			fade.Target = "Opacity";
			fade.Duration = TimeSpan.FromMilliseconds(180);
			fade.InsertKeyFrame(1f, 1f, ease);

			var slide = compositor.CreateVector3KeyFrameAnimation();
			slide.Target = "Translation";
			slide.Duration = TimeSpan.FromMilliseconds(180);
			slide.InsertKeyFrame(1f, Vector3.Zero, ease);

			visual.StartAnimation("Opacity", fade);
			visual.StartAnimation("Translation", slide);
		}

		private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
			=> Context.IsHorizontal = Root.ActualWidth >= Root.ActualHeight;

		private void MenuFlyoutItem_Tapped(object sender, TappedRoutedEventArgs e)
			=> ViewModel?.UpdateSelectedItemPreviewAsync(true);

		[DynamicWindowsRuntimeCast(typeof(UserControl))]
		private void FileTag_PointerEntered(object sender, PointerRoutedEventArgs e)
		{
			VisualStateManager.GoToState((UserControl)sender, "PointerOver", true);
		}

		[DynamicWindowsRuntimeCast(typeof(UserControl))]
		private void FileTag_PointerExited(object sender, PointerRoutedEventArgs e)
		{
			VisualStateManager.GoToState((UserControl)sender, "Normal", true);
		}

		private sealed partial class ObservableContext : ObservableObject
		{
			private bool isHorizontal = false;
			public bool IsHorizontal
			{
				get => isHorizontal;
				set => SetProperty(ref isHorizontal, value);
			}
		}

		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		[DynamicWindowsRuntimeCast(typeof(StackPanel))]
		private void TagItem_Tapped(object sender, TappedRoutedEventArgs e)
		{
			var tagName = ((sender as StackPanel)?.Children[1] as TextBlock)?.Text;
			if (tagName is null)
				return;

			contentPageContext.ShellPage?.SubmitSearch(FolderSearch.FormatTagQuery(tagName));
		}
	}
}