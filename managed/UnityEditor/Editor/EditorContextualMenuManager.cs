using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor.UIElements
{
    /// <summary>Editor-panel contextual menu manager (matches Unity 6000.0.71f1 Editor,
    /// tests/projects/uitkruntimecontrols cm.editor.* and tests/projects/uitkmacoscontext macos
    /// profile): triggers on right mouse release (or press / Ctrl+left press on macOS) and Menu
    /// key release, and builds a GenericMenu when populated.</summary>
    internal partial class EditorContextualMenuManager : ContextualMenuManager
    {
        public override void DisplayMenuIfEventMatches(EventBase evt, IEventHandler eventHandler)
        {
            if (evt == null) return;
            if (ContextualMenuManipulator.isOSXContextualMenuPlatform)
            {
                if (evt.eventTypeId == PointerDownEvent.TypeId()
                    || (evt.eventTypeId == PointerMoveEvent.TypeId() && ((PointerMoveEvent)evt).isPointerDown))
                {
                    var pe = (IPointerEvent)evt;
                    if (pe.button == 1 || (pe.button == 0 && pe.modifiers == EventModifiers.Control))
                    {
                        DisplayMenu(evt, eventHandler);
                        evt.StopPropagation();
                        return;
                    }
                }
            }
            else if (evt.eventTypeId == PointerUpEvent.TypeId()
                || (evt.eventTypeId == PointerMoveEvent.TypeId() && ((PointerMoveEvent)evt).isPointerUp))
            {
                var pe = (IPointerEvent)evt;
                if (pe.button == 1)
                {
                    DisplayMenu(evt, eventHandler);
                    evt.StopPropagation();
                    return;
                }
            }
            if (evt.eventTypeId == KeyUpEvent.TypeId() && evt is KeyUpEvent keyUp && keyUp.keyCode == KeyCode.Menu)
            {
                DisplayMenu(evt, eventHandler);
                evt.StopPropagation();
            }
        }

        protected internal override void DoDisplayMenu(DropdownMenu menu, EventBase triggerEvent)
        {
            if (menu == null) return;
            var gm = new GenericMenu { allowDuplicateNames = menu.allowDuplicateNames };
            foreach (var item in menu.MenuItems())
            {
                if (item is DropdownMenuAction action)
                {
                    if ((action.status & DropdownMenuAction.Status.Hidden) == DropdownMenuAction.Status.Hidden
                        || action.status == DropdownMenuAction.Status.None)
                        continue;
                    bool isChecked = (action.status & DropdownMenuAction.Status.Checked) != 0;
                    if ((action.status & DropdownMenuAction.Status.Disabled) == DropdownMenuAction.Status.Disabled)
                        gm.AddDisabledItem(new GUIContent(action.name), isChecked);
                    else
                        gm.AddItem(new GUIContent(action.name), isChecked, () => action.Execute());
                }
                else if (item is DropdownMenuSeparator sep)
                {
                    gm.AddSeparator(sep.subMenuPath);
                }
            }
            var pos = Vector2.zero;
            if (triggerEvent is IMouseEvent mouse) pos = mouse.mousePosition;
            else if (triggerEvent is IPointerEvent ptr) pos = ptr.position;
            else if (triggerEvent?.elementTarget != null) pos = triggerEvent.elementTarget.layout.center;
            gm.DropDown(new Rect(pos, Vector2.zero));
        }
    }
}
