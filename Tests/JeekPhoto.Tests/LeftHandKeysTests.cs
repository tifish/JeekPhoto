using Avalonia.Input;
using JeekPhoto.Client.Controls;

namespace JeekPhoto.Tests;

public class LeftHandKeysTests
{
    [Theory]
    [InlineData(Key.W, KeyModifiers.None, Key.Up)]
    [InlineData(Key.S, KeyModifiers.None, Key.Down)]
    [InlineData(Key.A, KeyModifiers.None, Key.Left)]
    [InlineData(Key.D, KeyModifiers.None, Key.Right)]
    [InlineData(Key.Up, KeyModifiers.None, Key.Up)]
    [InlineData(Key.Down, KeyModifiers.None, Key.Down)]
    [InlineData(Key.Left, KeyModifiers.None, Key.Left)]
    [InlineData(Key.Right, KeyModifiers.None, Key.Right)]
    [InlineData(Key.Q, KeyModifiers.None, Key.PageUp)]
    [InlineData(Key.E, KeyModifiers.None, Key.PageDown)]
    [InlineData(Key.PageUp, KeyModifiers.None, Key.PageUp)]
    [InlineData(Key.PageDown, KeyModifiers.None, Key.PageDown)]
    [InlineData(Key.Home, KeyModifiers.None, Key.Home)]
    [InlineData(Key.End, KeyModifiers.None, Key.End)]
    [InlineData(Key.Q, KeyModifiers.Shift, Key.Home)]
    [InlineData(Key.E, KeyModifiers.Shift, Key.End)]
    public void MapGridNavigation_MapsLeftHandAndStandardKeys(Key input, KeyModifiers modifiers, Key expected)
    {
        Assert.Equal(expected, LeftHandKeys.MapGridNavigation(input, modifiers));
    }

    [Theory]
    [InlineData(Key.A, KeyModifiers.Control)]
    [InlineData(Key.A, KeyModifiers.Alt)]
    [InlineData(Key.Left, KeyModifiers.Alt)]
    [InlineData(Key.Left, KeyModifiers.Control)]
    [InlineData(Key.S, KeyModifiers.Control)]
    [InlineData(Key.W, KeyModifiers.Shift)]
    [InlineData(Key.E, KeyModifiers.Control)]
    [InlineData(Key.Q, KeyModifiers.Control)]
    [InlineData(Key.F, KeyModifiers.None)]
    public void MapGridNavigation_LeavesModifierChordsAndOtherKeysAlone(Key input, KeyModifiers modifiers)
    {
        Assert.Equal(Key.None, LeftHandKeys.MapGridNavigation(input, modifiers));
    }

    [Theory]
    [InlineData(Key.W, KeyModifiers.None, Key.Up)]
    [InlineData(Key.S, KeyModifiers.None, Key.Down)]
    [InlineData(Key.A, KeyModifiers.None, Key.Left)]
    [InlineData(Key.D, KeyModifiers.None, Key.Right)]
    [InlineData(Key.F, KeyModifiers.None, Key.Enter)]
    [InlineData(Key.W, KeyModifiers.Control, Key.None)]
    [InlineData(Key.F, KeyModifiers.Control, Key.None)]
    [InlineData(Key.Up, KeyModifiers.None, Key.None)]
    public void MapMenuNavigation_MapsWasdAndFOnlyWithoutModifiers(Key input, KeyModifiers modifiers, Key expected)
    {
        Assert.Equal(expected, LeftHandKeys.MapMenuNavigation(input, modifiers));
    }

    [Fact]
    public void IsGridOpen_RespectsModifiersAndSpaceOption()
    {
        Assert.True(LeftHandKeys.IsGridOpen(Key.Enter, KeyModifiers.None));
        Assert.True(LeftHandKeys.IsGridOpen(Key.Enter, KeyModifiers.Control));
        Assert.True(LeftHandKeys.IsGridOpen(Key.F, KeyModifiers.None));
        Assert.False(LeftHandKeys.IsGridOpen(Key.F, KeyModifiers.Control));
        Assert.False(LeftHandKeys.IsGridOpen(Key.F, KeyModifiers.Control | KeyModifiers.Shift));
        Assert.False(LeftHandKeys.IsGridOpen(Key.Space, KeyModifiers.None, spaceOpens: false));
        Assert.True(LeftHandKeys.IsGridOpen(Key.Space, KeyModifiers.None, spaceOpens: true));
        Assert.False(LeftHandKeys.IsGridOpen(Key.Space, KeyModifiers.Control, spaceOpens: true));
    }

    [Fact]
    public void IsContextMenu_AcceptsAppsShiftF10AndBareC()
    {
        Assert.True(LeftHandKeys.IsContextMenu(Key.Apps, KeyModifiers.None));
        Assert.True(LeftHandKeys.IsContextMenu(Key.F10, KeyModifiers.Shift));
        Assert.False(LeftHandKeys.IsContextMenu(Key.F10, KeyModifiers.None));
        Assert.True(LeftHandKeys.IsContextMenu(Key.C, KeyModifiers.None));
        Assert.False(LeftHandKeys.IsContextMenu(Key.C, KeyModifiers.Control));
    }
}
