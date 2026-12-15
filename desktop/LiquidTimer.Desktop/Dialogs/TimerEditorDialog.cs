using System.Windows;
using System.Windows.Controls;
using LiquidTimer.Core;

namespace LiquidTimer.Desktop.Dialogs;

/// <summary>Combined add/edit + delete dialog mirroring TimerEditorSheet.</summary>
public sealed class TimerEditorDialog : Window
{
    public bool DeleteRequested { get; private set; }

    private TimerEditorDialog(App app, Guid? editUnitId, Window owner)
    {
        var store = app.Store;
        var editing = editUnitId is not null;
        var editUnit = editUnitId is { } id ? store.Unit(id) : null;

        var isLinked = editUnit is not null && (editUnit.Kind.IsLinked() || editUnit.PairID is not null);
        Guid? groupId = editUnit?.PairID;
        var drafts = new List<UnitDraft>();
        if (editUnit is not null)
        {
            if (isLinked)
            {
                foreach (var member in store.GroupMembers(editUnit))
                {
                    drafts.Add(UnitDraft.FromUnit(member));
                }
                while (drafts.Count < 2)
                {
                    drafts.Add(new UnitDraft());
                }
            }
            else
            {
                drafts.Add(UnitDraft.FromUnit(editUnit));
            }
        }
        else
        {
            drafts.Add(new UnitDraft());
        }

        Owner = owner;
        Title = editing ? "Edit Timer" : "New Timer";
        Width = 660;
        Height = 680;
        MinWidth = 560;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Ui.SetBrush(this, Control.BackgroundProperty, Ui.SolidBackgroundKey, SystemColors.WindowBrush);

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = Ui.Text(Title, 22, bold: true);
        heading.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(heading, 0);
        root.Children.Add(heading);

        var contentStack = new StackPanel { Orientation = Orientation.Vertical };

        var typeCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 12), HorizontalAlignment = HorizontalAlignment.Stretch };
        typeCombo.Items.Add("Standalone");
        typeCombo.Items.Add("Linked Group");
        typeCombo.SelectedIndex = isLinked ? 1 : 0;
        if (!editing)
        {
            contentStack.Children.Add(typeCombo);
        }

        var membersPanel = new StackPanel { Orientation = Orientation.Vertical };
        contentStack.Children.Add(membersPanel);

        var addMemberButton = Ui.Button("Add Member");
        addMemberButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        addMemberButton.Margin = new Thickness(0, 8, 0, 0);
        contentStack.Children.Add(addMemberButton);

        var hint = Ui.Text(
            "Target is used as the countdown goal. Resets clear elapsed time and record a history entry. Start and Stop are global controls on the Timers tab.",
            12,
            foregroundKey: Ui.SecondaryKey);
        hint.Margin = new Thickness(0, 12, 0, 0);
        contentStack.Children.Add(hint);

        void RebuildMembers()
        {
            membersPanel.Children.Clear();
            for (var index = 0; index < drafts.Count; index++)
            {
                var draft = drafts[index];
                var editor = new MemberEditor(draft, isLinked, index, drafts.Count, () =>
                {
                    if (drafts.Count > 2)
                    {
                        drafts.Remove(draft);
                        RebuildMembers();
                    }
                });
                var card = Ui.Card(editor, new Thickness(14), 10);
                card.Margin = new Thickness(0, 0, 0, 10);
                membersPanel.Children.Add(card);
            }
            addMemberButton.Visibility = isLinked ? Visibility.Visible : Visibility.Collapsed;
        }

        typeCombo.SelectionChanged += (_, _) =>
        {
            if (editing)
            {
                return;
            }
            var linked = typeCombo.SelectedIndex == 1;
            if (linked == isLinked)
            {
                return;
            }
            isLinked = linked;
            if (linked)
            {
                while (drafts.Count < 2)
                {
                    drafts.Add(new UnitDraft());
                }
            }
            else if (drafts.Count > 1)
            {
                drafts.RemoveRange(1, drafts.Count - 1);
            }
            RebuildMembers();
        };

        addMemberButton.Click += (_, _) =>
        {
            drafts.Add(new UnitDraft());
            RebuildMembers();
        };

        RebuildMembers();

        var scroll = new ScrollViewer
        {
            Content = contentStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        if (editing)
        {
            var deleteButton = Ui.Button(isLinked ? "Delete Linked Group" : "Delete Timer");
            deleteButton.Margin = new Thickness(0, 0, 8, 0);
            deleteButton.Click += (_, _) =>
            {
                DeleteRequested = true;
                DialogResult = true;
            };
            buttons.Children.Add(deleteButton);
        }
        var cancelButton = Ui.Button("Cancel");
        cancelButton.Margin = new Thickness(0, 0, 8, 0);
        cancelButton.IsCancel = true;
        cancelButton.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(cancelButton);
        var saveButton = Ui.Button("Save", accent: true);
        saveButton.IsDefault = true;
        saveButton.Click += (_, _) =>
        {
            var now = store.Now();
            if (!editing)
            {
                if (isLinked)
                {
                    store.AddGroup(drafts.Select(d => d.ToMemberSpec(linked: true)).ToList(), now);
                }
                else
                {
                    var d = drafts[0];
                    store.AddStandalone(d.Name, d.Kind(linked: false), d.TargetSeconds, d.Rule.ToRule(), now);
                }
                DialogResult = true;
                return;
            }

            if (editUnitId is not { } targetId)
            {
                DialogResult = true;
                return;
            }
            if (!isLinked)
            {
                var d = drafts[0];
                store.UpdateUnit(targetId, d.Name, d.Kind(linked: false), d.TargetSeconds, d.Rule.ToRule(), now);
                DialogResult = true;
                return;
            }

            var existingIds = groupId is { } gid
                ? store.State.Units.Where(u => u.PairID == gid).Select(u => u.Id).ToHashSet()
                : new HashSet<Guid>();
            foreach (var d in drafts.Where(d => d.OriginalId is not null))
            {
                store.UpdateUnit(d.OriginalId!.Value, d.Name, d.Kind(linked: true), d.TargetSeconds, d.Rule.ToRule(), now);
            }
            if (groupId is { } group)
            {
                foreach (var d in drafts.Where(d => d.OriginalId is null))
                {
                    store.AddGroupMember(group, d.ToMemberSpec(linked: true), now);
                }
            }
            var kept = drafts.Where(d => d.OriginalId is not null).Select(d => d.OriginalId!.Value).ToHashSet();
            foreach (var removed in existingIds.Where(existing => !kept.Contains(existing)))
            {
                store.RemoveMember(removed);
            }
            DialogResult = true;
        };
        buttons.Children.Add(saveButton);
        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);

        Content = root;
    }

    public static TimerEditorDialog Create(App app, Guid? editUnitId, Window owner) =>
        new(app, editUnitId, owner);

    private sealed class UnitDraft
    {
        public Guid? OriginalId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsCountdown { get; set; } = true;
        public int Hours { get; set; }
        public int Minutes { get; set; }
        public int Seconds { get; set; }
        public RuleDraft Rule { get; set; } = new();

        public double TargetSeconds => Math.Max(0, Hours * 3600 + Minutes * 60 + Seconds);

        public static UnitDraft FromUnit(TimerUnit unit)
        {
            var total = Math.Max(0, (int)Math.Round(unit.TargetSeconds, MidpointRounding.AwayFromZero));
            return new UnitDraft
            {
                OriginalId = unit.Id,
                Name = unit.Name,
                IsCountdown = unit.Kind.IsCountdown(),
                Hours = total / 3600,
                Minutes = (total % 3600) / 60,
                Seconds = total % 60,
                Rule = RuleDraft.FromRule(unit.ResetRule),
            };
        }

        public TimerKind Kind(bool linked) =>
            linked
                ? (IsCountdown ? TimerKind.LinkedDown : TimerKind.LinkedUp)
                : (IsCountdown ? TimerKind.StandaloneDown : TimerKind.StandaloneUp);

        public TimerMemberSpec ToMemberSpec(bool linked) =>
            new(Name, Kind(linked), TargetSeconds, Rule.ToRule());
    }

    private sealed class RuleDraft
    {
        public ResetRuleKind Kind { get; set; } = ResetRuleKind.None;
        public int Hour { get; set; }
        public int Minute { get; set; }
        public int Weekday { get; set; } = 1;
        public int Day { get; set; } = 1;
        public int IntervalHours { get; set; }
        public int IntervalMinutes { get; set; }
        public int IntervalSeconds { get; set; }
        public DateTimeOffset Anchor { get; set; } = DateTimeOffset.Now;

        public static RuleDraft FromRule(ResetRule rule)
        {
            var draft = new RuleDraft { Kind = rule.Kind };
            switch (rule.Kind)
            {
                case ResetRuleKind.Daily:
                    draft.Hour = rule.Hour;
                    draft.Minute = rule.Minute;
                    break;
                case ResetRuleKind.Weekly:
                    draft.Weekday = rule.Weekday;
                    draft.Hour = rule.Hour;
                    draft.Minute = rule.Minute;
                    break;
                case ResetRuleKind.Monthly:
                    draft.Day = rule.Day;
                    draft.Hour = rule.Hour;
                    draft.Minute = rule.Minute;
                    break;
                case ResetRuleKind.Custom:
                    var total = Math.Max(1, (int)Math.Round(rule.IntervalSeconds, MidpointRounding.AwayFromZero));
                    draft.IntervalHours = total / 3600;
                    draft.IntervalMinutes = (total % 3600) / 60;
                    draft.IntervalSeconds = total % 60;
                    draft.Anchor = rule.Anchor == default ? DateTimeOffset.Now : rule.Anchor;
                    break;
            }
            return draft;
        }

        public double IntervalTotalSeconds => Math.Max(1, IntervalHours * 3600 + IntervalMinutes * 60 + IntervalSeconds);

        public ResetRule ToRule() => Kind switch
        {
            ResetRuleKind.Daily => ResetRule.Daily(Hour, Minute),
            ResetRuleKind.Weekly => ResetRule.Weekly(Weekday, Hour, Minute),
            ResetRuleKind.Monthly => ResetRule.Monthly(Day, Hour, Minute),
            ResetRuleKind.Custom => ResetRule.Custom(IntervalTotalSeconds, Anchor),
            _ => ResetRule.None(),
        };
    }

    private sealed class MemberEditor : StackPanel
    {
        private readonly UnitDraft _draft;
        private readonly StackPanel _ruleDetail = new() { Orientation = Orientation.Vertical };
        private readonly bool _isLinked;

        public MemberEditor(UnitDraft draft, bool isLinked, int index, int count, Action remove)
        {
            _draft = draft;
            _isLinked = isLinked;
            Orientation = Orientation.Vertical;

            Children.Add(Ui.Text(isLinked ? $"Member {index + 1}" : "Timer", 15, bold: true).WithMargin(new Thickness(0, 0, 0, 8)));

            Children.Add(Ui.Text(isLinked ? "Member Name" : "Name", 12, foregroundKey: Ui.SecondaryKey));
            var name = Ui.TextBox(draft.Name, 200);
            name.Margin = new Thickness(0, 2, 0, 8);
            name.TextChanged += (_, _) => draft.Name = name.Text;
            Children.Add(name);

            Children.Add(Ui.Text("Direction", 12, foregroundKey: Ui.SecondaryKey));
            var direction = new ComboBox { Margin = new Thickness(0, 2, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
            direction.Items.Add("Countup");
            direction.Items.Add("Countdown");
            direction.SelectedIndex = draft.IsCountdown ? 1 : 0;
            direction.SelectionChanged += (_, _) => draft.IsCountdown = direction.SelectedIndex == 1;
            Children.Add(direction);

            var targetGrid = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var hours = new NumberField("Hours", 0, 99, draft.Hours);
            var minutes = new NumberField("Minutes", 0, 59, draft.Minutes);
            var seconds = new NumberField("Seconds", 0, 59, draft.Seconds);
            hours.ValueChanged = v => draft.Hours = v;
            minutes.ValueChanged = v => draft.Minutes = v;
            seconds.ValueChanged = v => draft.Seconds = v;
            targetGrid.Children.Add(hours);
            targetGrid.Children.Add(minutes);
            targetGrid.Children.Add(seconds);
            Children.Add(targetGrid);

            Children.Add(Ui.Text("Scheduled Reset", 12, foregroundKey: Ui.SecondaryKey));
            var ruleCombo = new ComboBox { Margin = new Thickness(0, 2, 0, 4), HorizontalAlignment = HorizontalAlignment.Stretch };
            ruleCombo.Items.Add("None");
            ruleCombo.Items.Add("Daily");
            ruleCombo.Items.Add("Weekly");
            ruleCombo.Items.Add("Monthly");
            ruleCombo.Items.Add("Custom Interval");
            ruleCombo.SelectedIndex = (int)draft.Rule.Kind;
            ruleCombo.SelectionChanged += (_, _) =>
            {
                draft.Rule.Kind = (ResetRuleKind)Math.Clamp(ruleCombo.SelectedIndex, 0, 4);
                BuildRuleDetail(draft.Rule);
            };
            Children.Add(ruleCombo);
            Children.Add(_ruleDetail);
            BuildRuleDetail(draft.Rule);

            if (isLinked && count > 2)
            {
                var removeButton = Ui.Button("Remove Member");
                removeButton.HorizontalAlignment = HorizontalAlignment.Left;
                removeButton.Margin = new Thickness(0, 8, 0, 0);
                removeButton.Click += (_, _) => remove();
                Children.Add(removeButton);
            }
        }

        private void BuildRuleDetail(RuleDraft rule)
        {
            _ruleDetail.Children.Clear();
            switch (rule.Kind)
            {
                case ResetRuleKind.None:
                    _ruleDetail.Children.Add(Ui.Text("No scheduled resets. Only manual resets apply.", 12, foregroundKey: Ui.SecondaryKey));
                    break;
                case ResetRuleKind.Daily:
                    AddTimeFields(rule);
                    break;
                case ResetRuleKind.Weekly:
                {
                    _ruleDetail.Children.Add(Ui.Text("Weekday", 12, foregroundKey: Ui.SecondaryKey));
                    var weekday = new ComboBox { Margin = new Thickness(0, 2, 0, 8), HorizontalAlignment = HorizontalAlignment.Stretch };
                    for (var day = 1; day <= 7; day++)
                    {
                        weekday.Items.Add(ResetRule.WeekdayLongName(day));
                    }
                    weekday.SelectedIndex = Math.Clamp(rule.Weekday - 1, 0, 6);
                    weekday.SelectionChanged += (_, _) => rule.Weekday = Math.Clamp(weekday.SelectedIndex + 1, 1, 7);
                    _ruleDetail.Children.Add(weekday);
                    AddTimeFields(rule);
                    break;
                }
                case ResetRuleKind.Monthly:
                {
                    var day = new NumberField("Day", 1, 31, Math.Clamp(rule.Day, 1, 31));
                    day.ValueChanged = v => rule.Day = v;
                    day.Margin = new Thickness(0, 0, 0, 8);
                    _ruleDetail.Children.Add(day);
                    AddTimeFields(rule);
                    break;
                }
                case ResetRuleKind.Custom:
                {
                    var grid = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
                    var ih = new NumberField("Hours", 0, 999, rule.IntervalHours);
                    var im = new NumberField("Minutes", 0, 59, rule.IntervalMinutes);
                    var isec = new NumberField("Seconds", 0, 59, rule.IntervalSeconds);
                    var note = Ui.Text(string.Empty, 12, foregroundKey: Ui.SecondaryKey);
                    void Refresh()
                    {
                        rule.IntervalHours = ih.Value;
                        rule.IntervalMinutes = im.Value;
                        rule.IntervalSeconds = isec.Value;
                        note.Text = $"Resets every {ResetRule.FormatInterval(rule.IntervalTotalSeconds)}. Anchor: {rule.Anchor.ToLocalTime():g}";
                    }
                    ih.ValueChanged = _ => Refresh();
                    im.ValueChanged = _ => Refresh();
                    isec.ValueChanged = _ => Refresh();
                    grid.Children.Add(ih);
                    grid.Children.Add(im);
                    grid.Children.Add(isec);
                    _ruleDetail.Children.Add(grid);
                    Refresh();
                    _ruleDetail.Children.Add(note);
                    break;
                }
            }
        }

        private void AddTimeFields(RuleDraft rule)
        {
            var grid = new StackPanel { Orientation = Orientation.Horizontal };
            var hour = new NumberField("Hour", 0, 23, Math.Clamp(rule.Hour, 0, 23));
            var minute = new NumberField("Minute", 0, 59, Math.Clamp(rule.Minute, 0, 59));
            hour.ValueChanged = v => rule.Hour = v;
            minute.ValueChanged = v => rule.Minute = v;
            grid.Children.Add(hour);
            grid.Children.Add(minute);
            _ruleDetail.Children.Add(grid);
        }
    }
}
