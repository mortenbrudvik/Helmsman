namespace Helmsman.Tests.Unit.Services;

/// <summary>
/// Unit tests for the destructive-chord rule (roadmap M1.5): which key chords send_keys refuses without an
/// explicit target, how the chord list is read from HELMSMAN_DESTRUCTIVE_CHORDS, and how a parsed key sequence
/// is turned into chords. Pure: nothing is sent.
/// </summary>
public class DestructiveChordTests
{
    private const ushort VkF4 = 0x73;
    private const ushort VkW = 0x57;
    private const ushort VkTab = 0x09;
    private const ushort VkLwin = 0x5B;

    private static InputGuardOptions Options(string? value) =>
        InputGuardOptions.FromEnvironment(name => name == InputGuardOptions.DestructiveChordsVariable ? value : null);

    private static DestructiveChord? Find(string keys, InputGuardOptions? options = null) =>
        Find(SendKeysParser.Parse(keys), options);

    private static DestructiveChord? Find(IReadOnlyList<InputEvent> events, InputGuardOptions? options = null) =>
        (options ?? InputGuardOptions.Default).FindDestructiveChord(events);

    private static KeyboardLayout Layout(nint layout) =>
        KeyboardLayout.Of(new FakeKeyboardLayoutWrapper { Layout = layout }, 0, capsLock: false);

    #region Chords

    [Fact]
    public void Chords_AltF4_IsF4WithAltHeld()
    {
        SendKeysParser.Chords(SendKeysParser.Parse("%{F4}")).Should().Equal(
            new KeyChord(KeyModifiers.Alt, InputEventKind.VirtualKey, VkF4));
    }

    [Fact]
    public void Chords_ModifiersApplyToTheNextKeyOnly()
    {
        // A capital is its key with Shift (roadmap M4.1)
        SendKeysParser.Chords(SendKeysParser.Parse("^wW")).Should().Equal(
            new KeyChord(KeyModifiers.Control, InputEventKind.VirtualKey, VkW),
            new KeyChord(KeyModifiers.Shift, InputEventKind.VirtualKey, VkW));
    }

    [Fact]
    public void Chords_AModifierSentAsItsOwnKey_HoldsNothing()
    {
        // {ALT} is pressed and released before {F4}: not a chord
        SendKeysParser.Chords(SendKeysParser.Parse("{ALT}{F4}")).Should().Equal(
            new KeyChord(KeyModifiers.None, InputEventKind.VirtualKey, VkF4));
    }

    [Fact]
    public void Parse_Hash_IsTheWindowsModifier_AndBracedHashTheCharacter()
    {
        // roadmap M4.1: # holds the Windows key, as in the destructive-chord settings; {#} types the character
        SendKeysParser.Parse("#l").First().Should().Be(InputEvent.Key(VkLwin, 0x0001));
        SendKeysParser.Parse("{#}").Should().Equal(InputEvent.Unicode('#', 0), InputEvent.Unicode('#', 0x0002));
    }

    [Fact]
    public void KeyPresses_ATappedModifier_IsAPressOfThatKey()
    {
        // {WIN} goes down and up with nothing in between: it opens the Start menu
        SendKeysParser.KeyPresses(SendKeysParser.Parse("{WIN}a")).Should().Equal(
            new KeyChord(KeyModifiers.None, InputEventKind.VirtualKey, VkLwin),
            new KeyChord(KeyModifiers.None, InputEventKind.VirtualKey, 0x41));
    }

    [Fact]
    public void KeyPresses_AModifierHeldForAKey_IsNotAPressOfItsOwn()
    {
        SendKeysParser.KeyPresses(SendKeysParser.Parse("%{TAB}")).Should().Equal(
            new KeyChord(KeyModifiers.Alt, InputEventKind.VirtualKey, VkTab));
        SendKeysParser.KeyPresses(SendKeysParser.Parse("#l")).Should().Equal(
            new KeyChord(KeyModifiers.Windows, InputEventKind.VirtualKey, 0x4C));
    }

    #endregion

    #region Keys after a chord that moves the focus

    [Theory]
    [InlineData("%{TAB}{ENTER}", "%{TAB}")] // Alt+Tab to the previous window, often the agent's terminal
    [InlineData("%{TAB}echo hi", "%{TAB}")]
    [InlineData("+%{TAB}x", "%{TAB}")]
    [InlineData("%{ESC}a", "%{ESC}")]
    [InlineData("^{ESC}notepad{ENTER}", "^{ESC}")]
    [InlineData("{WIN}cmd{ENTER}", "{LWIN}")]
    [InlineData("{RWIN}x", "{RWIN}")]
    [InlineData("%{SPACE}c", "%{SPACE}")] // the window menu's Close
    [InlineData("%{F4}n", "%{F4}")] // after a close, the next window gets the keys
    [InlineData("^w^w", "^w")]
    [InlineData("a%{TAB}b", "%{TAB}")]
    [InlineData("#rnotepad{ENTER}", "#r")] // Win+R opens Run: the keys would go there (roadmap M4.1)
    [InlineData("#{UP}x", "#{UP}")]
    [InlineData("+#sx", "+#s")]
    [InlineData("#hashtag", "#h")] // # is the Windows key; the character is {#}
    public void FindKeysAfterFocusChange_KeysAfterTheChord_FindsIt(string keys, string expectedSpec)
    {
        InputGuardOptions.Default.FindKeysAfterFocusChange(SendKeysParser.Parse(keys)).Should().Be(expectedSpec);
    }

    [Theory]
    [InlineData("%{TAB}")]
    [InlineData("^a%{TAB}")]
    [InlineData("{WIN}")]
    [InlineData("%{F4}")]
    [InlineData("^a{DELETE}")]
    [InlineData("{ALT}{TAB}x")] // Alt is released before Tab: not Alt+Tab
    [InlineData("^c{ESC}{ENTER}")]
    [InlineData("#r")] // a Windows-key chord as the last key
    [InlineData("{#}hashtag")]
    public void FindKeysAfterFocusChange_TheChordLastOrNoChord_FindsNothing(string keys)
    {
        InputGuardOptions.Default.FindKeysAfterFocusChange(SendKeysParser.Parse(keys)).Should().BeNull();
    }

    [Theory]
    [InlineData("% c")] // a literal space with Alt held: Windows opens the window menu on it as on {SPACE}
    [InlineData("+% c")]
    [InlineData("%\tx")] // a literal tab with Alt held
    public void FindKeysAfterFocusChange_AnotherSpellingOfAFocusChord_FindsItToo(string keys)
    {
        InputGuardOptions.Default.FindKeysAfterFocusChange(SendKeysParser.Parse(keys)).Should().NotBeNull();
    }

    [Fact]
    public void Chords_ACharacterThatHasItsOwnKey_CountsAsThatKey()
    {
        // The parser sends a space as a Unicode character; a window acts on Alt and that character as on Alt+Space
        SendKeysParser.Chords(SendKeysParser.Parse("% ")).Should().Equal(
            new KeyChord(KeyModifiers.Alt, InputEventKind.VirtualKey, 0x20));
        SendKeysParser.KeyPresses(SendKeysParser.Parse("%\t")).Should().Equal(
            new KeyChord(KeyModifiers.Alt, InputEventKind.VirtualKey, VkTab));
        SendKeysParser.KeyPresses([InputEvent.Unicode('w', 0)]).Should().Equal(
            new KeyChord(KeyModifiers.None, InputEventKind.VirtualKey, VkW));
    }

    [Fact]
    public void Chords_OtherCharacters_StayCharacters()
    {
        SendKeysParser.Chords(SendKeysParser.Parse("%-")).Should().Equal(
            new KeyChord(KeyModifiers.Alt, InputEventKind.Unicode, '-'));
    }

    [Fact]
    public void FindDestructiveChord_ACharacterSpellingOfAConfiguredChord_IsFound()
    {
        // Ctrl+Space configured as destructive: a literal space with Ctrl held is the same key press
        Find("^ ", Options("^{SPACE}")).Should().NotBeNull();
    }

    [Theory]
    [InlineData("user@example.de")] // '@' is AltGr+Q on a German keyboard: not Ctrl+Alt+Q, so not ^q
    [InlineData("{{}\\{}}[]{~}|€")]
    public void FindDestructiveChord_AnAltGrCharacter_IsACharacter_NotACtrlAltChord(string keys)
    {
        // roadmap M4.1: AltGr goes out as the left Ctrl and the right Alt, which the chord readers read as a character
        var events = KeySpecParser.Parse(keys, Layout(FakeKeyboardLayoutWrapper.German)).Events;

        Find(events).Should().BeNull();
        InputGuardOptions.Default.FindKeysAfterFocusChange(events).Should().BeNull();
        SendKeysParser.Chords(events).Should().OnlyContain(c => c.Modifiers == KeyModifiers.None || c.Modifiers == KeyModifiers.Shift);
    }

    [Theory]
    [InlineData("a@b{{}c\\d")]
    [InlineData("€$[]")]
    public void FindKeysAfterFocusChange_NorwegianAltGrCharacters_AreCharacters(string keys)
    {
        var events = KeySpecParser.Parse(keys, Layout(FakeKeyboardLayoutWrapper.Norwegian)).Events;

        InputGuardOptions.Default.FindKeysAfterFocusChange(events).Should().BeNull();
        SendKeysParser.Chords(events).Should().OnlyContain(c => c.Modifiers == KeyModifiers.None || c.Modifiers == KeyModifiers.Shift);
    }

    [Theory]
    [InlineData("^%q")]
    [InlineData("^q")]
    [InlineData("^@")] // Ctrl with the AltGr character on the Q key: the explicit Ctrl is the generic one, and counts
    public void FindDestructiveChord_AnExplicitCtrl_OnAnAltGrLayout_StillMatches(string keys)
    {
        Find(KeySpecParser.Parse(keys, Layout(FakeKeyboardLayoutWrapper.German)).Events)!.Spec.Should().Be("^q");
    }

    [Fact]
    public void Chords_AnExplicitAltWithAnAltGrCharacter_IsAnAltChord()
    {
        SendKeysParser.Chords(KeySpecParser.Parse("%@", Layout(FakeKeyboardLayoutWrapper.Norwegian)).Events).Should().Equal(
            new KeyChord(KeyModifiers.Alt, InputEventKind.VirtualKey, '2'));
    }

    [Theory]
    [InlineData("%-", "%-")]
    [InlineData("^{+}", "^{+}")]
    [InlineData("^{OEM_2}", "^/")] // other punctuation is named by its key
    public void FindDestructiveChord_AConfiguredPunctuationChord_MatchesTheKeyOfTheLayout(string configured, string keys)
    {
        // send_keys sends punctuation as the key of the target's layout (roadmap M4.1), not as Unicode
        var layout = KeyboardLayout.Of(new FakeKeyboardLayoutWrapper { Layout = FakeKeyboardLayoutWrapper.Us }, 0, capsLock: false);

        Options(configured).FindDestructiveChord(KeySpecParser.Parse(keys, layout).Events)!.Spec.Should().Be(configured);
    }

    [Fact]
    public void FindKeysAfterFocusChange_ConfiguredDestructiveChords_CountToo()
    {
        var options = Options("^{F5}");

        options.FindKeysAfterFocusChange(SendKeysParser.Parse("^{F5}x")).Should().Be("^{F5}");
        options.FindKeysAfterFocusChange(SendKeysParser.Parse("%{TAB}x")).Should().Be("%{TAB}", "the focus chords are fixed");
    }

    #endregion

    #region The default list

    [Theory]
    [InlineData("%{F4}", "%{F4}")]
    [InlineData("%{f4}", "%{F4}")]
    [InlineData("+%{F4}", "%{F4}")] // more modifiers: still Alt+F4
    [InlineData("^w", "^w")]
    [InlineData("^W", "^w")]
    [InlineData("^+w", "^w")] // Ctrl+Shift+W closes the whole browser window
    [InlineData("^q", "^q")]
    [InlineData("^+{ESC}", "^+{ESC}")]
    [InlineData("^{F4}", "^{F4}")] // closes the document or tab
    [InlineData("abc^w", "^w")] // anywhere in the sequence
    public void FindDestructiveChord_DefaultList_FindsTheChord(string keys, string expectedSpec)
    {
        Find(keys)!.Spec.Should().Be(expectedSpec);
    }

    [Theory]
    [InlineData("{F4}")]
    [InlineData("w")]
    [InlineData("%w")]
    [InlineData("{ALT}{F4}")]
    [InlineData("^{ESC}")] // Start menu, not Task Manager
    [InlineData("^c")]
    [InlineData("{#}l")] // the character '#', then 'l'
    public void FindDestructiveChord_DefaultList_IgnoresOtherKeys(string keys)
    {
        Find(keys).Should().BeNull();
    }

    [Fact]
    public void Default_ListsTheRoadmapChords()
    {
        InputGuardOptions.Default.DestructiveChords.Select(c => c.Spec)
            .Should().Equal("%{F4}", "^w", "^q", "^{F4}", "^+{ESC}", "#l");
        InputGuardOptions.Default.InvalidChordEntries.Should().BeEmpty();
        InputGuardOptions.Default.DestructiveChordSource.Should().Be(InputGuardOptions.DefaultSource);
    }

    [Fact]
    public void Default_WinL_IsTheWindowsModifierWithL()
    {
        InputGuardOptions.Default.DestructiveChords.Single(c => c.Spec == "#l").Chord.Should().Be(
            new KeyChord(KeyModifiers.Windows, InputEventKind.VirtualKey, 0x4C));
    }

    #endregion

    #region HELMSMAN_DESTRUCTIVE_CHORDS

    [Fact]
    public void FromEnvironment_ReplacesTheDefaults()
    {
        // Arrange
        var options = Options("^{F4}  %{F4}");

        // Assert
        options.DestructiveChords.Select(c => c.Spec).Should().Equal("^{F4}", "%{F4}");
        options.DestructiveChordSource.Should().Be(InputGuardOptions.DestructiveChordsVariable);
        Find("^{F4}", options).Should().NotBeNull();
        Find("^w", options).Should().BeNull();
    }

    [Fact]
    public void FromEnvironment_DefaultEntry_KeepsTheDefaultsAndAddsMore()
    {
        Options("default ^{F5}").DestructiveChords.Select(c => c.Spec)
            .Should().Equal("%{F4}", "^w", "^q", "^{F4}", "^+{ESC}", "#l", "^{F5}");
    }

    [Fact]
    public void FromEnvironment_None_TurnsTheRuleOff()
    {
        Find("%{F4}", Options("none")).Should().BeNull();
    }

    [Fact]
    public void FromEnvironment_EntriesThatAreNotOneChord_AreReported_AndKeepTheDefaultsInForce()
    {
        // Arrange - a sequence, an unknown key and an unclosed brace
        var options = Options("^a{DELETE} ^{NOPE} %{F4 ^{F5}");

        // Assert - fails closed: a mistyped entry must not silently remove Alt+F4 and the others
        options.InvalidChordEntries.Should().Equal("^a{DELETE}", "^{NOPE}", "%{F4");
        options.DestructiveChords.Select(c => c.Spec).Should().Equal("^{F5}", "%{F4}", "^w", "^q", "^{F4}", "^+{ESC}", "#l");
    }

    [Fact]
    public void FromEnvironment_CommaSeparatedList_IsInvalid_SoTheDefaultsStay()
    {
        // Copying HELMSMAN_DENY_PROCESSES' comma style: one entry that is not one chord
        var options = Options("%{F4},^w");

        options.InvalidChordEntries.Should().Equal("%{F4},^w");
        options.DestructiveChords.Select(c => c.Spec).Should().Equal(InputGuardOptions.DefaultDestructiveChords);
        Find("%{F4}", options).Should().NotBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void FromEnvironment_Unset_UsesTheDefaults(string? value)
    {
        Options(value).DestructiveChords.Should().HaveCount(InputGuardOptions.DefaultDestructiveChords.Count);
    }

    #endregion

    #region Set in code (an app that embeds the engine)

    [Fact]
    public void ForChords_BuildsTheChords_AndAnEmptyListTurnsTheRuleOff()
    {
        // Each entry read as the variable reads one, so code and variable agree on what a chord is
        var options = InputGuardOptions.ForChords(["^{F4}", "%{F4}", "^+."], "Glimt settings");
        var off = InputGuardOptions.ForChords([], "Glimt settings");

        options.DestructiveChords.Should().BeEquivalentTo(Options("^{F4} %{F4} ^+.").DestructiveChords, o => o.WithStrictOrdering());
        options.InvalidChordEntries.Should().BeEmpty();
        options.DestructiveChordSource.Should().Be("Glimt settings");
        Find("^{F4}", options).Should().NotBeNull();
        Find("^w", options).Should().BeNull();
        off.DestructiveChords.Should().BeEmpty();
        off.DestructiveChordSource.Should().Be("Glimt settings");
        Find("%{F4}", off).Should().BeNull();
        InputGuardOptions.ForChords(InputGuardOptions.DefaultDestructiveChords, "app").DestructiveChords
            .Should().BeEquivalentTo(InputGuardOptions.Default.DestructiveChords, o => o.WithStrictOrdering());
    }

    [Fact]
    public void ForChords_AnEntryThatIsNotOneChord_Throws()
    {
        // A sequence, an unknown key, a keyword the variable knows, two chords in one entry, and a blank: all named at once
        var act = () => InputGuardOptions.ForChords(["^w", "^a{DELETE}", "^{NOPE}", "none", "%{F4} ^w", " "], "app");

        act.Should().Throw<ArgumentException>()
            .WithMessage("*'^a{DELETE}', '^{NOPE}', 'none', '%{F4} ^w', ' ' are not one key chord in send_keys syntax*")
            .And.Message.Should().NotContain("'^w'");
        FluentActions.Invoking(() => InputGuardOptions.ForChords(["^w"], "")).Should().Throw<ArgumentException>();
    }

    #endregion
}
