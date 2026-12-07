// Copyright (c) Files Community
// Licensed under the MIT License.

using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.DataTransfer.DragDrop;

namespace Files.App.Helpers
{
	/// <summary>
	/// Centralizes the mapping from keyboard modifiers and drag context to the drop operation and
	/// its caption, so every drop target resolves Copy/Move/Link the same way instead of repeating
	/// the ladder inline.
	/// </summary>
	public static class DragDropHelpers
	{
		/// <summary>
		/// Resolves the default drop operation and the caption resource key for a drag over a folder
		/// or the current directory, from the held modifiers and the drag context.
		/// </summary>
		/// <param name="modifiers">The modifier keys held during the drag.</param>
		/// <param name="isTargetZip">Whether the source or destination is an archive, which only supports copy.</param>
		/// <param name="isSameDrive">Whether the dragged items already live on the destination's drive, which defaults to move.</param>
		/// <returns>
		/// The accepted operation and the unformatted caption resource key (resolve with
		/// <c>GetLocalizedResource()</c> and <c>string.Format</c> with the target name).
		/// </returns>
		public static (DataPackageOperation Operation, string CaptionResource) GetDropOperationAndCaption(
			DragDropModifiers modifiers,
			bool isTargetZip,
			bool isSameDrive)
		{
			// Alt, or Ctrl+Shift, creates a shortcut.
			if (modifiers.HasFlag(DragDropModifiers.Alt) || modifiers.HasFlag(DragDropModifiers.Control | DragDropModifiers.Shift))
				return (DataPackageOperation.Link, Strings.LinkToFolderCaptionText);

			// Ctrl copies.
			if (modifiers.HasFlag(DragDropModifiers.Control))
				return (DataPackageOperation.Copy, Strings.CopyToFolderCaptionText);

			// Shift moves. Some applications such as Edge can't raise the drop event by the Move flag
			// alone (#14008), so Move is paired with Copy here and everywhere a move is offered.
			if (modifiers.HasFlag(DragDropModifiers.Shift))
				return (DataPackageOperation.Move | DataPackageOperation.Copy, Strings.MoveToFolderCaptionText);

			// Archives only support copying into or out of them.
			if (isTargetZip)
				return (DataPackageOperation.Copy, Strings.CopyToFolderCaptionText);

			// Items already on the destination's drive default to a move, matching File Explorer.
			if (isSameDrive)
				return (DataPackageOperation.Move | DataPackageOperation.Copy, Strings.MoveToFolderCaptionText);

			return (DataPackageOperation.Copy, Strings.CopyToFolderCaptionText);
		}
	}
}
