using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Timelapse.DataStructures;
using Timelapse.Enums;
using Timelapse.QuickPaste;
using Timelapse.Util;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Keyboard-driven marking of runs of files, for culling large image sets quickly.
    //   A            start a deletion range at the current file
    //   X            set the delete flag from the start of the range up to, but not including, the current file
    //   1 - 9        apply that QuickPaste entry to the current file, then show the next file.
    //                A pending deletion range is flagged first, exactly as X would.
    //   F            give the files from the last labelled file up to, but not including, the current file the same entry
    //   Shift        with X or F, includes the current file; with 1 - 9, stays on the current file
    //   S            set the delete flag on the current file only, then show the next file. Shift+X does the same when no range is pending.
    //   Ctrl+Z       undo the last of the above
    //   Escape       cancel the pending range
    // Only one range is pending at a time. It is drawn as a band on the file navigation slider.
    public partial class TimelapseWindow
    {
        private enum RangeKind
        {
            None,
            Delete,
            Label
        }

        // A pending range starts at Row. FileID is the file that was at Row when the range started:
        // if a different file is there now, the file table changed and the range is no longer meaningful.
        private readonly record struct RangeState(RangeKind Kind, int Row, long FileID, QuickPasteEntry Entry);

        private sealed class RangeUndoRecord
        {
            public readonly List<(long FileID, string DataLabel, string Value)> PreviousValues = [];
            public List<ColumnTuplesWithWhere> Updates = [];
            public RangeState StateBefore;
            public int Row;
            public long FileID;
            public string Description;
        }

        private const int RangeUndoLimit = 50;
        private static readonly Brush RangeDeleteBrush = RangeMarking_CreateBrush(0xC6, 0x28, 0x28);
        private static readonly Brush RangeLabelBrush = RangeMarking_CreateBrush(0x2E, 0x7D, 0x32);
        private static readonly Brush RangeNeutralBrush = RangeMarking_CreateBrush(0x42, 0x42, 0x42);

        private RangeState _range;
        private readonly List<RangeUndoRecord> _rangeUndo = [];
        private bool _rangeIsOwnNavigation;
        private Border _rangeBand;
        private TextBlock _rangeText;
        private DispatcherTimer _rangeNoticeTimer;
        private string _rangeNotice;
        private Brush _rangeNoticeBrush;

        #region Key handling
        // Returns true if the key was one of the range marking keys, in which case nothing else should act on it.
        private bool RangeMarking_TryHandleKey(KeyEventArgs currentKey, int keyRepeatCount)
        {
            if (State.IsViewOnly || MarkableCanvas.IsThumbnailGridVirtualizedVisible)
            {
                return false;
            }

            Key key = currentKey.Key;
            ModifierKeys modifiers = Keyboard.Modifiers;
            if (key == Key.Escape)
            {
                // Escape is also how the user leaves a data field, so it only cancels a range when no field has the focus.
                // Either way, the key carries on to its usual handling.
                if (_range.Kind != RangeKind.None
                    && (FocusManager.GetFocusedElement(this) is not { } focused || !Constant.Control.KeyboardInputTypes.Contains(focused.GetType())))
                {
                    _range = default;
                    RangeMarking_Notice("Range cancelled", RangeNeutralBrush);
                }
                return false;
            }

            bool isShift = modifiers == ModifierKeys.Shift;
            bool isPlainOrShift = modifiers == ModifierKeys.None || isShift;
            int digit = key is >= Key.D1 and <= Key.D9 ? key - Key.D1 + 1
                : key is >= Key.NumPad1 and <= Key.NumPad9 ? key - Key.NumPad1 + 1
                : 0;

            Action action;
            if (key == Key.A && modifiers == ModifierKeys.None)
            {
                action = RangeMarking_StartDeleteRange;
            }
            else if (key == Key.X && isPlainOrShift)
            {
                action = () => RangeMarking_FlagForDeletion(isShift);
            }
            else if (key == Key.S && modifiers == ModifierKeys.None)
            {
                action = RangeMarking_FlagCurrentForDeletion;
            }
            else if (key == Key.F && isPlainOrShift)
            {
                action = () => RangeMarking_Fill(isShift);
            }
            else if (digit > 0 && isPlainOrShift)
            {
                action = () => RangeMarking_Label(digit, !isShift);
            }
            else if (key == Key.Z && modifiers == ModifierKeys.Control)
            {
                action = RangeMarking_Undo;
            }
            else
            {
                return false;
            }

            // A key that is held down acts once
            if (keyRepeatCount == 0)
            {
                RangeMarking_EnsureInitialized();
                FilePlayer_Stop();
                action();
            }
            return true;
        }
        #endregion

        #region Actions
        private void RangeMarking_StartDeleteRange()
        {
            if (RangeMarking_TryGetCurrent(out int row, out long fileID))
            {
                _range = new(RangeKind.Delete, row, fileID, null);
                RangeMarking_Notice("Delete range starts here", RangeDeleteBrush);
            }
        }

        private void RangeMarking_FlagForDeletion(bool includeCurrent)
        {
            if (!RangeMarking_TryGetCurrent(out int row, out long fileID))
            {
                return;
            }
            if (_range.Kind != RangeKind.Delete || !RangeMarking_IsRangeValid())
            {
                if (includeCurrent)
                {
                    // With no range, including the current file means just the current file
                    RangeMarking_FlagCurrentForDeletion();
                    return;
                }
                RangeMarking_Notice("No delete range. Press A where it should start.", RangeNeutralBrush);
                return;
            }
            int last = includeCurrent ? row : row - 1;
            if (last < _range.Row)
            {
                RangeMarking_Notice(row < _range.Row ? "This is before the start of the delete range" : "Nothing to flag yet", RangeNeutralBrush);
                return;
            }

            int count = last - _range.Row + 1;
            RangeUndoRecord undo = RangeMarking_CreateUndo(row, fileID, $"flagged {count:N0} for deletion");
            RangeMarking_Set(undo, Constant.DatabaseColumn.DeleteFlag, Constant.BooleanValue.True, _range.Row, last);
            _range = default;
            RangeMarking_SaveAndAddUndo(undo);
            RangeMarking_ShowAfterWrite(row, includeCurrent, includeCurrent);
            RangeMarking_Notice($"Flagged {count:N0} for deletion   ·   Ctrl+Z to undo", RangeDeleteBrush);
        }

        // Flag only the current file, whatever range is pending, and leave that range as it is.
        private void RangeMarking_FlagCurrentForDeletion()
        {
            if (!RangeMarking_TryGetCurrent(out int row, out long fileID))
            {
                return;
            }
            RangeUndoRecord undo = RangeMarking_CreateUndo(row, fileID, "flagged 1 for deletion");
            RangeMarking_Set(undo, Constant.DatabaseColumn.DeleteFlag, Constant.BooleanValue.True, row, row);
            RangeMarking_SaveAndAddUndo(undo);
            RangeMarking_ShowAfterWrite(row, true, true);
            RangeMarking_Notice("Flagged for deletion", RangeDeleteBrush);
        }

        private void RangeMarking_Label(int entryNumber, bool advance)
        {
            if (!RangeMarking_TryGetCurrent(out int row, out long fileID))
            {
                return;
            }
            QuickPasteEntry entry = quickPasteEntries != null && entryNumber <= quickPasteEntries.Count ? quickPasteEntries[entryNumber - 1] : null;
            List<(string DataLabel, string Value)> values = RangeMarking_GetEntryValues(entry);
            if (values.Count == 0)
            {
                RangeMarking_Notice($"There is no QuickPaste entry {entryNumber}. Press Q to create one.", RangeNeutralBrush);
                return;
            }

            RangeUndoRecord undo = RangeMarking_CreateUndo(row, fileID, $"labelled as {entry.Title}");
            bool isDeleteRangePending = _range.Kind == RangeKind.Delete && RangeMarking_IsRangeValid();
            int flagged = 0;
            if (isDeleteRangePending && row > _range.Row)
            {
                // The user stopped on a file to keep, so everything before it in the range goes, as if X had been pressed first.
                flagged = row - _range.Row;
                RangeMarking_Set(undo, Constant.DatabaseColumn.DeleteFlag, Constant.BooleanValue.True, _range.Row, row - 1);
            }
            foreach ((string dataLabel, string value) in values)
            {
                RangeMarking_Set(undo, dataLabel, value, row, row);
            }

            // A deletion range that starts after this file is left pending, as labelling a file behind it says nothing about the range.
            if (!(isDeleteRangePending && row < _range.Row))
            {
                _range = new(RangeKind.Label, row, fileID, entry);
            }
            RangeMarking_SaveAndAddUndo(undo);
            RangeMarking_ShowAfterWrite(row, true, advance);
            RangeMarking_Notice(flagged > 0 ? $"{entry.Title}   ·   flagged {flagged:N0} before it for deletion" : entry.Title, RangeLabelBrush);
        }

        private void RangeMarking_Fill(bool includeCurrent)
        {
            if (!RangeMarking_TryGetCurrent(out int row, out long fileID))
            {
                return;
            }
            if (_range.Kind != RangeKind.Label || !RangeMarking_IsRangeValid())
            {
                RangeMarking_Notice("Nothing to fill from. Press 1 - 9 on the first image of the series.", RangeNeutralBrush);
                return;
            }
            int last = includeCurrent ? row : row - 1;
            if (last <= _range.Row)
            {
                RangeMarking_Notice(row < _range.Row ? "This is before the labelled image" : "Nothing to fill yet", RangeNeutralBrush);
                return;
            }

            QuickPasteEntry entry = _range.Entry;
            int count = last - _range.Row + 1;
            RangeUndoRecord undo = RangeMarking_CreateUndo(row, fileID, $"filled {count:N0} as {entry.Title}");
            foreach ((string dataLabel, string value) in RangeMarking_GetEntryValues(entry))
            {
                RangeMarking_Set(undo, dataLabel, value, _range.Row, last);
            }
            _range = default;
            RangeMarking_SaveAndAddUndo(undo);
            RangeMarking_ShowAfterWrite(row, includeCurrent, includeCurrent);
            RangeMarking_Notice($"{entry.Title}: {count:N0} images   ·   Ctrl+Z to undo", RangeLabelBrush);
        }

        private void RangeMarking_Undo()
        {
            if (_rangeUndo.Count == 0)
            {
                RangeMarking_Notice("Nothing to undo", RangeNeutralBrush);
                return;
            }
            RangeUndoRecord undo = _rangeUndo[^1];
            _rangeUndo.RemoveAt(_rangeUndo.Count - 1);

            // Files are restored by ID, so this stays correct even if the selection or sort order has changed since.
            Database.FileDatabase fileDatabase = DataHandler.FileDatabase;
            List<ColumnTuplesWithWhere> updates = new(undo.PreviousValues.Count);
            foreach ((long id, string dataLabel, string value) in undo.PreviousValues)
            {
                fileDatabase.FileTable.Find(id)?.SetValueFromDatabaseString(dataLabel, value);
                updates.Add(RangeMarking_CreateUpdate(id, dataLabel, value));
            }
            if (updates.Count > 0)
            {
                fileDatabase.UpdateFiles(updates);
            }

            // Put the user back where they were, with the range they had.
            _range = undo.StateBefore;
            if (fileDatabase.IsFileRowInRange(undo.Row) && fileDatabase.FileTable[undo.Row].ID == undo.FileID && DataHandler.ImageCache.CurrentRow != undo.Row)
            {
                RangeMarking_Navigate(() => FileShow(undo.Row));
            }
            else
            {
                RangeMarking_Navigate(() => TryFileShowWithoutSliderCallback(DirectionEnum.None));
            }
            RangeMarking_Notice("Undone: " + undo.Description, RangeNeutralBrush);
        }
        #endregion

        #region Reading and writing values
        private bool RangeMarking_TryGetCurrent(out int row, out long fileID)
        {
            fileID = 0;
            row = DataHandler?.ImageCache?.CurrentRow ?? Constant.DatabaseValues.InvalidRow;
            if (DataHandler?.FileDatabase == null || !DataHandler.FileDatabase.IsFileRowInRange(row))
            {
                return false;
            }
            fileID = DataHandler.FileDatabase.FileTable[row].ID;
            return true;
        }

        private bool RangeMarking_IsRangeValid()
        {
            return _range.Kind != RangeKind.None
                   && DataHandler?.FileDatabase != null
                   && DataHandler.FileDatabase.IsFileRowInRange(_range.Row)
                   && DataHandler.FileDatabase.FileTable[_range.Row].ID == _range.FileID;
        }

        // The values a QuickPaste entry would paste, as they are stored in the database.
        // As with pasting, only the entry's items marked for use, and whose control is visible, are included.
        private List<(string DataLabel, string Value)> RangeMarking_GetEntryValues(QuickPasteEntry entry)
        {
            List<(string DataLabel, string Value)> values = [];
            if (entry?.Items == null)
            {
                return values;
            }
            foreach (QuickPasteItem item in entry.Items)
            {
                if (!item.Use || !DataEntryControls.ControlsByDataLabelThatAreVisible.ContainsKey(item.DataLabel))
                {
                    continue;
                }
                string value = item.Value ?? string.Empty;
                switch (item.ControlType)
                {
                    case Constant.Control.Flag:
                    case Constant.DatabaseColumn.DeleteFlag:
                        value = string.Equals(value, Constant.BooleanValue.True, StringComparison.OrdinalIgnoreCase)
                            ? Constant.BooleanValue.True
                            : Constant.BooleanValue.False;
                        break;
                    case Constant.Control.DateTime_:
                        if (!DateTimeHandler.TryParseDatabaseOrDisplayDateTime(value, out DateTime dateTime))
                        {
                            continue;
                        }
                        value = DateTimeHandler.ToStringDatabaseDateTime(dateTime);
                        break;
                    case Constant.Control.Date_:
                        if (!DateTimeHandler.TryParseDatabaseOrDisplayDate(value, out DateTime date))
                        {
                            continue;
                        }
                        value = DateTimeHandler.ToStringDatabaseDate(date);
                        break;
                }
                values.Add((item.DataLabel, value));
            }
            return values;
        }

        // Set one field on the files in rows from..to, noting in the undo record every value that changes.
        // The file table is changed here, and the database when the undo record is saved, so that by the time a key has been handled
        // its effect is complete and the next key, however soon it comes, acts on the result.
        // This deliberately does not go through the data entry controls: their writes are deferred, and go to whichever file is current
        // when they run, which is the wrong file once the view has moved on.
        private void RangeMarking_Set(RangeUndoRecord undo, string dataLabel, string value, int from, int to)
        {
            for (int row = from; row <= to; row++)
            {
                DataTables.ImageRow file = DataHandler.FileDatabase.FileTable[row];
                string previous = file.GetValueDatabaseString(dataLabel);
                if (previous != value)
                {
                    undo.PreviousValues.Add((file.ID, dataLabel, previous));
                    undo.Updates.Add(RangeMarking_CreateUpdate(file.ID, dataLabel, value));
                    file.SetValueFromDatabaseString(dataLabel, value);
                }
            }
        }

        private static ColumnTuplesWithWhere RangeMarking_CreateUpdate(long fileID, string dataLabel, string value)
        {
            ColumnTuplesWithWhere update = new();
            update.Columns.Add(new(dataLabel, value));
            update.SetWhere(fileID);
            return update;
        }

        private RangeUndoRecord RangeMarking_CreateUndo(int row, long fileID, string description)
        {
            return new()
            {
                StateBefore = _range,
                Row = row,
                FileID = fileID,
                Description = description
            };
        }

        // Write the changes made by RangeMarking_Set to the database in one transaction, and make them undoable
        private void RangeMarking_SaveAndAddUndo(RangeUndoRecord undo)
        {
            if (undo.Updates.Count > 0)
            {
                DataHandler.FileDatabase.UpdateFiles(undo.Updates);
            }
            undo.Updates = null;
            _rangeUndo.Add(undo);
            if (_rangeUndo.Count > RangeUndoLimit)
            {
                _rangeUndo.RemoveAt(0);
            }
        }
        #endregion

        #region Navigation
        // After a write: if the current file was changed, either move on to the next file or redisplay it so its controls show the new values.
        private void RangeMarking_ShowAfterWrite(int row, bool currentWasChanged, bool advance)
        {
            if (!currentWasChanged)
            {
                return;
            }
            bool isLastFile = row >= DataHandler.FileDatabase.CountAllCurrentlySelectedFiles - 1;
            RangeMarking_Navigate(() => TryFileShowWithoutSliderCallback(advance && !isLastFile ? DirectionEnum.Next : DirectionEnum.None));
        }

        // Navigation done by range marking itself, which must not be mistaken for the user jumping elsewhere.
        private void RangeMarking_Navigate(Action navigate)
        {
            _rangeIsOwnNavigation = true;
            try
            {
                navigate();
            }
            finally
            {
                _rangeIsOwnNavigation = false;
            }
        }

        private void RangeMarking_SliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
        {
            // Stepping through files, or by episode with shift, extends the range. Anything else is a jump (the slider, Find, a dogear,
            // a new selection), after which the range would cover files the user never looked at.
            if (_range.Kind != RangeKind.None
                && !_rangeIsOwnNavigation
                && Math.Abs(args.NewValue - args.OldValue) > 1
                && !IsCondition.IsKeyShiftDown())
            {
                _range = default;
                RangeMarking_Notice("Range cancelled, as you jumped to another image", RangeNeutralBrush);
                return;
            }
            RangeMarking_UpdateDisplay();
        }
        #endregion

        #region Display
        private static Brush RangeMarking_CreateBrush(byte red, byte green, byte blue)
        {
            SolidColorBrush brush = new(Color.FromArgb(0xE6, red, green, blue));
            brush.Freeze();
            return brush;
        }

        // The band and text are created here rather than in the XAML, and only once a range marking key is first used.
        private void RangeMarking_EnsureInitialized()
        {
            if (_rangeBand != null)
            {
                return;
            }

            _rangeBand = new()
            {
                Height = 5,
                CornerRadius = new(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            if (FileNavigatorSlider.Parent is Grid sliderGrid)
            {
                Grid.SetColumn(_rangeBand, Grid.GetColumn(FileNavigatorSlider));
                Panel.SetZIndex(_rangeBand, 10);
                sliderGrid.Children.Add(_rangeBand);
            }

            _rangeText = new()
            {
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                Padding = new(12, 4, 12, 5),
                Margin = new(0, 20, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            if (MarkableCanvas.Parent is Panel imagePanel)
            {
                Panel.SetZIndex(_rangeText, 10);
                imagePanel.Children.Add(_rangeText);
            }

            _rangeNoticeTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
            _rangeNoticeTimer.Tick += (_, _) =>
            {
                _rangeNoticeTimer.Stop();
                _rangeNotice = null;
                RangeMarking_UpdateDisplay();
            };
            FileNavigatorSlider.ValueChanged += RangeMarking_SliderValueChanged;
            FileNavigatorSlider.SizeChanged += (_, _) => RangeMarking_UpdateDisplay();
        }

        // Show a short message over the image for a few seconds.
        private void RangeMarking_Notice(string text, Brush brush)
        {
            _rangeNotice = text;
            _rangeNoticeBrush = brush;
            _rangeNoticeTimer?.Stop();
            _rangeNoticeTimer?.Start();
            RangeMarking_UpdateDisplay();
        }

        private void RangeMarking_UpdateDisplay()
        {
            if (_rangeBand == null)
            {
                return;
            }
            if (_range.Kind != RangeKind.None && !RangeMarking_IsRangeValid())
            {
                // The file table changed under the range
                _range = default;
            }

            int current = DataHandler?.ImageCache?.CurrentRow ?? Constant.DatabaseValues.InvalidRow;
            bool isRangePending = _range.Kind != RangeKind.None && current >= 0;
            Brush rangeBrush = _range.Kind == RangeKind.Delete ? RangeDeleteBrush : RangeLabelBrush;

            // The band on the slider, from the start of the range to the current file
            if (isRangePending)
            {
                double start = RangeMarking_GetSliderPosition(Math.Min(_range.Row, current));
                double end = RangeMarking_GetSliderPosition(Math.Max(_range.Row, current));
                _rangeBand.Margin = new(Math.Max(0, start - 1), 0, 0, 0);
                _rangeBand.Width = Math.Max(3, end - start + 2);
                _rangeBand.Background = rangeBrush;
                _rangeBand.Visibility = Visibility.Visible;
            }
            else
            {
                _rangeBand.Visibility = Visibility.Collapsed;
            }

            // The text over the image: a recent notice, otherwise what the pending range would do
            string text = _rangeNotice;
            Brush textBrush = _rangeNoticeBrush;
            if (text == null && isRangePending)
            {
                int count = current - _range.Row;
                textBrush = rangeBrush;
                if (_range.Kind == RangeKind.Delete)
                {
                    text = count > 0 ? $"Delete range: {count:N0}   ·   X flags them"
                        : count == 0 ? "Delete range starts here"
                        : "Before the start of the delete range";
                }
                else if (count > 1)
                {
                    text = $"{_range.Entry.Title}   ·   F labels {count - 1:N0} more";
                }
            }
            if (text == null)
            {
                _rangeText.Visibility = Visibility.Collapsed;
            }
            else
            {
                _rangeText.Text = text;
                _rangeText.Background = textBrush;
                _rangeText.Visibility = Visibility.Visible;
            }
        }

        // The horizontal position, within the slider's grid cell, of the centre of the slider's thumb when it is on the given row
        private double RangeMarking_GetSliderPosition(int row)
        {
            int count = DataHandler.FileDatabase.CountAllCurrentlySelectedFiles;
            double fraction = count > 1 ? Math.Clamp(row / (count - 1.0), 0, 1) : 0;
            if (_rangeBand.Parent is UIElement cell
                && FileNavigatorSlider.Template?.FindName("PART_Track", FileNavigatorSlider) is Track { Thumb: not null, ActualWidth: > 0 } track)
            {
                double thumbWidth = track.Thumb.ActualWidth;
                double origin = track.TranslatePoint(new(thumbWidth / 2, 0), cell).X;
                return origin + fraction * (track.ActualWidth - thumbWidth);
            }
            // The slider's template has no track to measure, so assume a typical thumb width
            const double assumedThumbWidth = 11;
            return FileNavigatorSlider.Margin.Left + assumedThumbWidth / 2 + fraction * Math.Max(0, FileNavigatorSlider.ActualWidth - assumedThumbWidth);
        }
        #endregion
    }
}
