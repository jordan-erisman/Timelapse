using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media;
using Timelapse.ControlsMetadata;
using Timelapse.DebuggingSupport;
using Timelapse.Enums;
using Timelapse.Util;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

// ReSharper disable once CheckNamespace
namespace Timelapse
{
    // Keyboard shortcuts
    public partial class TimelapseWindow
    {
        // Set to true when arrow-key navigation is in auto-repeat; cleared on KeyUp after running deferred side-effects.
        private bool _keyNavSkipSideEffects;

        // Held arrow-key navigation is paced by the render loop instead of by the keyboard's repeat rate.
        private static readonly TimeSpan HeldKeyMaximumWaitForDecode = TimeSpan.FromMilliseconds(250);
        private readonly Stopwatch _heldKeyClock = new();
        private Key _heldKey;
        private DirectionEnum _heldKeyDirection;
        private double _heldKeyImagesOwed;
        private TimeSpan _heldKeyLastFrame;
        private TimeSpan _heldKeyLastShown;

        #region Callbacks - PreviewKeyDown and PreviewKeyUp
        // If its an arrow key and the textbox doesn't have the focus,
        // navigate left/right image or up/down to look at differenced image
        private void Window_PreviewKeyDown(object sender, KeyEventArgs currentKey)
        {
            if (DataHandler == null ||
                DataHandler.FileDatabase == null ||
                DataHandler.FileDatabase.CountAllCurrentlySelectedFiles == 0)
            {
                // PERHAPS BUG - this only works when the datagrid pane is in a tab, and when files are loaded.
                // Maybe we need to change the enable state?
                // TODO: Not really sure what these keys do.
                switch (currentKey.Key)
                {
                    case Key.Home:
                        ImageSetPane.IsEnabled = true;
                        ImageSetPane.IsSelected = true;
                        break;
                    case Key.End:
                        DataGridPane.IsEnabled = true;
                        DataGridPane.IsSelected = true;
                        // ToDo If its floating, we should really be making it topmost by iterating through the floating windows and set it. e.g., by if (this.DataGridPane.IsFloating){}
                        break;
                }
                return; // No images are loaded, so don't try to interpret any keys
            }
            Handle_PreviewKeyDown(currentKey, false);
        }

        // There is a bug in avalondock, where a floating window will always have the IsRepeat set to true. 
        // Thus we have to implement our own version of it
        private void Window_PreviewKeyUp(object sender, KeyEventArgs currentKey)
        {
            // Force the end of a key repeat cycle
            State.ResetKeyRepeat();

            // If arrow-key auto-repeat was in progress, run the side-effects that were deferred during repeat
            // and re-enable both prefetch directions now that navigation has stopped.
            HeldKeyNavigation_Stop();
        }
        #endregion

        #region Arrow key navigation, including paced navigation while the key is held
        // Show the next / previous file, or the start of the next / previous episode if shift is down.
        private void ArrowKeyNavigate(DirectionEnum direction, bool isHeld)
        {
            int increment = 1;
            if (IsCondition.IsKeyShiftDown())
            {
                if (DataHandler.ImageCache.Current == null)
                {
                    // Shouldn't happen
                    TracePrint.NullException(nameof(DataHandler.ImageCache.Current));
                    return;
                }
                long currentFileID = DataHandler.ImageCache.Current.ID;
                if (Episodes.Episodes.GetIncrementToNextEpisode(DataHandler.FileDatabase.FileTable, DataHandler.FileDatabase.GetFileOrNextFileIndex(currentFileID), direction, out increment)
                    && Episodes.Episodes.ShowEpisodes == false)
                {
                    // turn on Episode display if its not already on
                    EpisodeShowHide(true);
                }
            }

            // Autocomplete and glow updates are skipped while the key is held; they run once when it is released.
            _keyNavSkipSideEffects = isHeld;
            // While held, prefetch only in the direction of travel, and deeper the faster the user is going.
            // On a single press both directions are enabled since we can't predict which way the user will go next.
            DataHandler.ImageCache.PrefetchForwardEnabled = !isHeld || direction == DirectionEnum.Next;
            DataHandler.ImageCache.PrefetchBackwardEnabled = !isHeld || direction == DirectionEnum.Previous;
            DataHandler.ImageCache.PrefetchDepthWhenNavigating = Math.Clamp((int)Math.Ceiling(State.HeldKeyImagesPerSecond / 10.0),
                Constant.ImageValues.BitmapPrefetchDepthWhenNavigatingMinimum, Constant.ImageValues.BitmapPrefetchDepthWhenNavigatingMaximum);
            TryFileShowWithoutSliderCallback(direction, increment);
        }

        private void HeldKeyNavigation_Start(Key key, DirectionEnum direction)
        {
            if (_heldKeyClock.IsRunning && _heldKey == key)
            {
                return;
            }
            HeldKeyNavigation_Stop();
            _heldKey = key;
            _heldKeyDirection = direction;
            _heldKeyImagesOwed = 1; // the user is already holding, so show the next image on the first frame
            _heldKeyLastFrame = TimeSpan.Zero;
            _heldKeyLastShown = TimeSpan.Zero;
            _heldKeyClock.Restart();
            CompositionTarget.Rendering += HeldKeyNavigation_Frame;
        }

        // Safe to call when held-key navigation isn't running.
        private void HeldKeyNavigation_Stop()
        {
            if (_heldKeyClock.IsRunning)
            {
                _heldKeyClock.Reset();
                CompositionTarget.Rendering -= HeldKeyNavigation_Frame;
            }
            if (_keyNavSkipSideEffects)
            {
                // Run the side-effects that were deferred while the key was held,
                // and re-enable both prefetch directions now that navigation has stopped.
                _keyNavSkipSideEffects = false;
                if (DataHandler?.ImageCache != null)
                {
                    DataHandler.ImageCache.PrefetchForwardEnabled = true;
                    DataHandler.ImageCache.PrefetchBackwardEnabled = true;
                }
                DataEntryControls.AutocompletionUpdateWithCurrentRowValues();
                CopyPreviousValuesSetEnableStatePreviewsAndGlowsAsNeeded();
            }
        }

        // Invoked once per rendered frame while an arrow key is held. Shows at most one image per frame,
        // paced so that the average rate is State.HeldKeyImagesPerSecond.
        private void HeldKeyNavigation_Frame(object sender, EventArgs e)
        {
            // Check the key itself rather than rely on KeyUp, which never arrives if the window loses focus while the key is down.
            if (!Keyboard.IsKeyDown(_heldKey) || IsDuplicatingInOverview || DataHandler?.ImageCache == null)
            {
                HeldKeyNavigation_Stop();
                return;
            }

            TimeSpan now = _heldKeyClock.Elapsed;
            _heldKeyImagesOwed += (now - _heldKeyLastFrame).TotalSeconds * State.HeldKeyImagesPerSecond;
            _heldKeyLastFrame = now;
            if (_heldKeyImagesOwed < 1)
            {
                return;
            }

            // If the next image is still decoding, wait for it rather than block the UI thread,
            // but never wait so long that navigation appears stuck.
            if (!IsCondition.IsKeyShiftDown() && !MarkableCanvas.IsThumbnailGridVirtualizedVisible && now - _heldKeyLastShown < HeldKeyMaximumWaitForDecode)
            {
                int nextRow = DataHandler.ImageCache.CurrentRow + (_heldKeyDirection == DirectionEnum.Next ? 1 : -1);
                if (DataHandler.FileDatabase.IsFileRowInRange(nextRow)
                    && !DataHandler.FileDatabase.FileTable[nextRow].IsVideo
                    && !DataHandler.ImageCache.IsBitmapCached(nextRow))
                {
                    _heldKeyImagesOwed = 1;
                    return;
                }
            }

            // Carry over at most one owed image so that a slow frame is followed by a catch-up, not a burst.
            _heldKeyImagesOwed = Math.Min(_heldKeyImagesOwed - 1, 1);
            _heldKeyLastShown = now;
            ArrowKeyNavigate(_heldKeyDirection, true);
        }
        #endregion

        #region Handle PreviewKeyDown - This actually does all the work
        public void Handle_PreviewKeyDown(KeyEventArgs currentKey, bool forceSendToMainWindow)
        {
            // Check the arguments for null 
            ThrowIf.IsNullArgument(currentKey, nameof(currentKey));

            if (IsDuplicatingInOverview)
            {
                // File table positions are changing, so nothing should act on them
                currentKey.Handled = true;
                return;
            }

            // QuickPaste shortcut key?
            // If so, translate key into a quickpaste shortcut key. 
            //        send it to the Quickpaste window and mark the event as handled.
            if (IsCondition.IsKeyControlDown() &&
                 (currentKey.Key is >= Key.D0 and <= Key.D9 || currentKey.Key is >= Key.NumPad0 and <= Key.NumPad9))
            {
                if (quickPasteWindow is { Visibility: Visibility.Visible })
                {
                    // The quickpaste window is visible, and thus able to take shortcuts.
                    string key = new KeyConverter().ConvertToString(currentKey.Key);
                    if (key == null)
                    {
                        // Shouldn't happen
                        TracePrint.NullException(nameof(key));
                        return;
                    }
                    if (key.StartsWith("NumPad"))
                    {
                        key = key.Remove(0, 6);
                    }
                    if (Int32.TryParse(key, out int shortcutIndex) && shortcutIndex != 0)
                    {
                        if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift))
                        {
                            // if Shift is pressed, this specifies the quickkey range 10 - 18, so we add 9 to it.
                            shortcutIndex += 9;
                        }
                        quickPasteWindow.TryQuickPasteShortcut(shortcutIndex);
                        currentKey.Handled = true;
                    }
                }
                return;
            }

            // Ctrl+Space: toggle video play/pause regardless of where keyboard focus currently is.
            // Plain Space already does this via MarkableCanvas_PreviewKeyDown, but that only fires
            // while focus is within MarkableCanvas itself - when a data entry control has focus,
            // Space is correctly consumed by the control instead (e.g. typing a space), so Ctrl+Space
            // is offered as an alternative that works either way. TryTogglePlayOrPause already no-ops
            // (returns false) if the video player isn't visible, so no separate check is needed here;
            // Handled is only set on an actual toggle, so this doesn't swallow Ctrl+Space when there's
            // no video to play.
            if (currentKey.Key == Key.Space && IsCondition.IsKeyControlDown())
            {
                if (MarkableCanvas.VideoPlayer.TryTogglePlayOrPause())
                {
                    currentKey.Handled = true;
                }
                return;
            }

            // Next, - but only if forceSendToMainWindow is true,
            // don't interpret keyboard shortcuts if the focus is on a control in the control grid, as the text entered may be directed
            // to the controls within it. That is, if a textbox or combo box or other control has the focus, then take no as this is normal text input
            // and NOT a shortcut key.  Similarly, if a menu is displayed keys it should be directed to the menu rather than interpreted as
            // shortcuts.
            if (forceSendToMainWindow == false && SendKeyToDataEntryControlOrMenu(currentKey))
            {
                return;
            }

            // Now test for particular shortcut keys and take the appropriate action as needed
            int keyRepeatCount = State.GetKeyRepeatCount(currentKey);
            if (RangeMarking_TryHandleKey(currentKey, keyRepeatCount))
            {
                currentKey.Handled = true;
                return;
            }
            switch (currentKey.Key)
            {
                case Key.F:
                    if (IsCondition.IsKeyControlDown())
                    {
                        // Open the FindBox
                        FindBoxSetVisibility(true);
                    }
                    break;

                case Key.S:
                    // Open the custom select dialog.
                    if (IsCondition.IsKeyControlDown() && !currentKey.IsRepeat)
                    {

                        // TODO not sure if this allows the custom select dialog to be opened when it shouldn't be...
                        // should add further checks perhaps?
                        this.MenuItemSelectCustomSelection_Click(null, null);
                    }
                    break;

                case Key.F5:
                    // Refresh the current selection
                    if (!currentKey.IsRepeat)
                    {
                        this.MenuItemSelectReselect_Click(null, null);
                    }
                    break;

                case Key.B:
                    // Save a Bookmark of the current pan / zoom level of the image
                    MarkableCanvas.SetBookmark();
                    break;

                case Key.Escape:
                    // Set focus to MarkableCanvas
                    TrySetKeyboardFocusToMarkableCanvas(false, currentKey);
                    break;


                case Key.OemPlus: // +
                case Key.Add:
                    // Restore the zoom level / pan coordinates of the bookmark
                    MarkableCanvas.ApplyBookmark();
                    break;


                case Key.OemMinus: // -
                case Key.Subtract:
                    // Restore the zoom level / pan coordinates of the bookmark
                    MarkableCanvas.ZoomOutAllTheWay();
                    break;


                case Key.K:
                    // Dogear the current image or switch between the dogear and the last seen image
                    if (this.MarkableCanvas.IsThumbnailGridVirtualizedVisible)
                    {
                        return;
                    }

                    if (IsCondition.IsKeyShiftDown())
                    {
                        // shift-K: Set the dogear to the current image
                        this.ImageDogear?.TrySetDogearToCurrentImage();
                    }
                    else
                    {
                        // K: Toggle to/from the doggeared image from/to the last seen images
                        if (this.ImageDogear != null)
                        {
                            int index = this.ImageDogear.TryGetDogearOrPreviouslySeenImageIndex();
                            if (index != Constant.DatabaseValues.InvalidRow)
                            {
                                // Show the image at the bookmark index
                                this.FileShow(index);
                            }
                        }
                    }
                    break;

                case Key.M:
                    // Toggle the magnifying glass on and off
                    MenuItemDisplayMagnifyingGlass_Click(this, null);
                    break;

                case Key.U:
                    // Increase the magnifing glass zoom level
                    FilePlayer_Stop();      // In case the FilePlayer is going
                    MarkableCanvas.MagnifierOrOffsetChangeZoomLevel(ZoomDirection.ZoomIn);
                    break;

                case Key.D:
                    // Decrease the magnifing glass zoom level
                    if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
                    {
                        if (!currentKey.IsRepeat)
                        {
                            if (!currentKey.IsRepeat && Control.ModifierKeys == (Keys.Control | Keys.Shift))
                            {
                                // ctl-shift-D: Duplicate record with defaults
                                MenuItemEditDuplicateRecord_Click(this.MenuItemDuplicateRecordUsingDefaultValues, null);
                            }
                            else
                            {
                                // ctl-d: Duplicate record with current values
                                MenuItemEditDuplicateRecord_Click(this.MenuItemDuplicateRecordUsingCurrentValues, null);
                            }
                        }
                    }
                    else
                    {
                        FilePlayer_Stop();      // In case the FilePlayer is going
                        MarkableCanvas.MagnifierOrOffsetChangeZoomLevel(ZoomDirection.ZoomOut);
                    }
                    break;

                case Key.Right:
                case Key.Left:
                case Key.PageDown:
                case Key.PageUp:
                    // next /previous image
                    // Note that if individual data entry controls have the focus (see DataEntryControls.cs),
                    // they will handle left/right arrow keys themselves, and only pass the key to here if Ctl is pressed
                    // This allows more flexible shortcut use. For example:
                    // - if a control has the focus, it
                    //    - uses the left/right for its own navigation, but
                    //    - passes Ctl-left/right to here to navigate images and episodes.
                    // - if the markable canvas has the focus, it
                    //   - also allows the left/right to be used to navigate images and episodes.
                    FilePlayer_Stop();      // In case the FilePlayer is going
                    var direction = currentKey.Key is Key.Right or Key.PageDown
                        ? DirectionEnum.Next
                        : DirectionEnum.Previous;
                    if (keyRepeatCount == 0)
                    {
                        HeldKeyNavigation_Stop();
                        ArrowKeyNavigate(direction, false);
                    }
                    else
                    {
                        // The key is being held. Its repeat events only start the paced navigation,
                        // which then runs at the user's chosen speed until the key is released.
                        HeldKeyNavigation_Start(currentKey.Key, direction);
                    }
                    break;

                case Key.Up:
                case Key.Down:
                    // See  constraints to Left/Right arrow keys, as similar constraints apply here.
                    // Single view 
                    // - Up/Down image processing
                    // - Ctl and Ctl-Shift Up/Down - Same 
                    // Overview    ud - next row
                    // - Up/Down - Next row
                    // - Ctl Up/Down - next row
                    // - Ctl Shift UD - next page
                    bool up = currentKey.Key == Key.Up;
                    if (IsDisplayingMultipleImagesInOverview())
                    {
                        // Go to next row in the overview
                        FilePlayer.Direction = up ? DirectionEnum.Previous : DirectionEnum.Next;
                        if (IsCondition.IsKeyShiftDown())
                        {
                            FilePlayer_ScrollPage();
                        }
                        else
                        {
                            FilePlayer_ScrollRow();
                        }
                    }
                    else if (MarkableCanvas.IsThumbnailGridVirtualizedVisible)
                    {
                        // Go to next/previous row or page in the virtual grid
                        FilePlayer.Direction = up ? DirectionEnum.Previous : DirectionEnum.Next;
                        if (IsCondition.IsKeyShiftDown())
                        {
                            FilePlayer_ScrollPage();
                        }
                        else
                        {
                            FilePlayer_ScrollRow();
                        }
                    }
                    else
                    {
                        // show visual difference to next image
                        FilePlayer_Stop(); // In case the FilePlayer is going
                        if (up)
                        {
                            TryViewPreviousOrNextDifference();
                        }
                        else
                        {
                            TryViewCombinedDifference();
                        }
                    }
                    break;

                case Key.C:
                    if (State.IsViewOnly == false)
                    {
                        // We only allow this shortcut if we are not in viewonly mode, as its an editing operation
                        CopyPreviousValues_Click();
                    }
                    break;

                case Key.E:
                    MenuItemEpisodeShowHide_Click(null, null);
                    break;

                case Key.Q:
                    // Toggle the QuickPaste window
                    if (quickPasteWindow == null || (quickPasteWindow.Visibility != Visibility.Visible))
                    {
                        if (State.IsViewOnly == false)
                        {
                            // We only allow this shortcut if we are not in viewonly mode, as it is editing oriented
                            QuickPasteWindowShow();
                        }
                    }
                    else
                    {
                        QuickPasteWindowHide();
                    }
                    break;

                case Key.Tab:
                    FilePlayer_Stop(); // In case the FilePlayer is going
                    if (IsFocusedControlInAMetadataEntryPanel(this))
                    {
                        // We don't want to interpret tabs on controls in MetadataEntryPanels.
                        // Yes, its a hack but I can't figure out the focus otherwise.
                        return;
                    }
                    MoveFocusToNextOrPreviousControlOrCopyPreviousButton(IsCondition.IsKeyShiftDown());
                    break;

                case Key.Home:
                case Key.End:
                    {
                        DataGridPane.IsActive = true;
                        break;
                    }

                default:
                    return;
            }
            currentKey.Handled = true;

        }

        // Returns true if the currently focused element is contained by a MetadataEntryPanel
        private static bool IsFocusedControlInAMetadataEntryPanel(TimelapseWindow mainWindow)
        {
            // Test to see if a parent of this control (generically a FrameworkElement)
            // is a MetadataEntryPanel (typical test)
            // or a Popup (rare test, to catch the case when a user tabs from a MultilineText)
            if (FocusManager.GetFocusedElement(mainWindow) is FrameworkElement focusedFrameworkElement)
            {
                DependencyObject visParent = VisualTreeHelper.GetParent(focusedFrameworkElement);
                MetadataDataEntryPanel panel = null;
                bool isPopup = false;
                while (panel == null && visParent != null)
                {
                    var logicalRoot = LogicalTreeHelper.GetParent(visParent);
                    if (logicalRoot is Popup)
                    {
                        isPopup = true;
                        break;
                    }
                    panel = visParent as MetadataDataEntryPanel;
                    visParent = VisualTreeHelper.GetParent(visParent);
                }
                return (panel != null || isPopup);
            }
            // NOt sure what it is, so just say its not in the MetadataPanel
            return false;
        }
        #endregion
    }
}
