// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Editor.Core;

/// <summary>The commands of the Edit menu and their shortcuts, which go to the focused panel.</summary>
public enum EditCommand
{
    /// <summary>Copies the selection to the clipboard and removes it.</summary>
    Cut,
    /// <summary>Copies the selection to the clipboard.</summary>
    Copy,
    /// <summary>Adds what is on the clipboard.</summary>
    Paste,
    /// <summary>Makes a copy of the selection next to it.</summary>
    Duplicate,
    /// <summary>Starts renaming the selection.</summary>
    Rename,
    /// <summary>Removes the selection.</summary>
    Delete,
    /// <summary>Moves the panel's view to show the selection.</summary>
    FrameSelected,
    /// <summary>Selects everything the panel shows.</summary>
    SelectAll,
    /// <summary>Selects the parents of the selection in its place.</summary>
    SelectParent,
    /// <summary>Selects the children of the selection in its place.</summary>
    SelectChildren,
}

/// <summary>
/// Implemented by a panel that carries out the Edit menu's commands on what it shows. The commands, from the menu or
/// their shortcuts, go to the focused panel, and are greyed out when it does not implement this.
/// </summary>
public interface IEditCommandTarget
{
    /// <summary>Whether the panel can carry out a command right now.</summary>
    /// <param name="command">The command to check.</param>
    /// <returns><c>true</c> if the command can run; otherwise <c>false</c>, which greys it out in the menu.</returns>
    bool CanExecute(EditCommand command);

    /// <summary>Carries out a command. Only called when <see cref="CanExecute"/> allows it.</summary>
    /// <param name="command">The command to carry out.</param>
    void Execute(EditCommand command);
}
