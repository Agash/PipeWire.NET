#pragma warning disable IDE0380 // The modifier makes the callers vouch for what they pass (see the safety notes); the rule only looks at the body.
namespace PipeWire.NET.Interop;

/// <summary>
/// The <c>spa_hook_list</c> operations a SPA object implemented here needs, ported from
/// <c>spa/utils/hook.h</c> and <c>spa/utils/list.h</c>.
/// </summary>
/// <remarks>
/// <para>
/// Hand-written because upstream's are <c>static inline</c>: there is no symbol to bind and nothing
/// for ClangSharp to emit a declaration for, the same reason <c>spa_dll_update</c> is ported in
/// <c>PipeWireRateController</c>. Each method is the upstream function of the same name, statement
/// for statement; the list is intrusive, so every pointer written here is into memory the caller owns.
/// </para>
/// <para>
/// Why an object needs a list rather than one stored listener: the node or device implemented here is
/// listened to by more than whoever exported it. The audio adapter that wraps an exported node keeps
/// its own listener on it for good, and <c>spa_node_enum_params_sync</c> adds a temporary one for each
/// synchronous query and removes it with <c>spa_hook_remove</c>, which unlinks it from whatever list
/// it is on. A single stored listener would be overwritten by the temporary one and then point at a
/// hook that is gone.
/// </para>
/// </remarks>
internal static class SpaHookList
{
    // SAFETY: the lists and hooks are the callers', who change them only on the loop.

    /// <summary><c>spa_hook_list_init</c>.</summary>
    /// <safety>The list can be written.</safety>
    internal static unsafe void Init(spa_hook_list* list)
    {
        unsafe
        {
            ListInit(&list->list);
        }
    }

    /// <summary><c>spa_hook_list_is_empty</c>.</summary>
    /// <safety>The list is initialised.</safety>
    internal static unsafe bool IsEmpty(spa_hook_list* list)
    {
        unsafe
        {
            return list->list.next == &list->list;
        }
    }

    /// <summary><c>spa_hook_list_append</c>: zeroes the caller's hook, sets its callbacks, links it at the tail.</summary>
    /// <safety>The lists are initialised, and what goes into them stays valid until it is removed.</safety>
    internal static unsafe void Append(spa_hook_list* list, spa_hook* hook, void* funcs, void* data)
    {
        unsafe
        {
            *hook = default;
            hook->cb.funcs = funcs;
            hook->cb.data = data;
            ListInsert(list->list.prev, &hook->link);
        }
    }

    /// <summary>
    /// <c>spa_hook_list_isolate</c>: moves every hook to <paramref name="save"/> and leaves
    /// <paramref name="hook"/> alone on the list, so what is emitted next reaches only the new listener.
    /// </summary>
    /// <safety>The lists are initialised, and what goes into them stays valid until it is removed.</safety>
    internal static unsafe void Isolate(
        spa_hook_list* list,
        spa_hook_list* save,
        spa_hook* hook,
        void* funcs,
        void* data
    )
    {
        unsafe
        {
            Init(save);
            ListInsertList(&save->list, &list->list);
            Init(list);
            Append(list, hook, funcs, data);
        }
    }

    /// <summary><c>spa_hook_list_join</c>: puts the saved hooks back, ahead of the new one.</summary>
    /// <safety>The lists are initialised, and what goes into them stays valid until it is removed.</safety>
    internal static unsafe void Join(spa_hook_list* list, spa_hook_list* save)
    {
        unsafe
        {
            ListInsertList(&list->list, &save->list);
        }
    }

    /// <summary><c>spa_hook_list_call</c>: goes through the listeners; the current one may remove itself.</summary>
    /// <safety>The list stays valid during the walk.</safety>
    internal static unsafe Hooks Walk(spa_hook_list* list)
    {
        unsafe
        {
            return new Hooks(list);
        }
    }

    /// <summary><c>spa_hook_remove</c>: takes a hook off its list, under the lock of the loop that walks it.</summary>
    /// <param name="hook">The hook. One that was never on a list, or null, is left alone.</param>
    /// <safety>The hook is in a list, or zeroed.</safety>
    internal static unsafe void Remove(spa_hook* hook)
    {
        if (hook is null)
        {
            return;
        }

        unsafe
        {
            if (hook->link.prev is not null && hook->link.next is not null)
            {
                hook->link.prev->next = hook->link.next;
                hook->link.next->prev = hook->link.prev;
                hook->link.next = null;
                hook->link.prev = null;
            }

            if (hook->removed is not null)
            {
                hook->removed(hook);
            }
        }
    }

    // spa_list_init
    private static unsafe void ListInit(spa_list* list)
    {
        unsafe
        {
            list->next = list;
            list->prev = list;
        }
    }

    // spa_list_insert
    private static unsafe void ListInsert(spa_list* list, spa_list* elem)
    {
        unsafe
        {
            elem->prev = list;
            elem->next = list->next;
            list->next = elem;
            elem->next->prev = elem;
        }
    }

    // spa_list_insert_list
    private static unsafe void ListInsertList(spa_list* list, spa_list* other)
    {
        unsafe
        {
            if (other->next == other)
                return;

            other->next->prev = list;
            other->prev->next = list->next;
            list->next->prev = other->prev;
            list->next = other->next;
        }
    }

    /// <summary>The hooks of a list, for <see langword="foreach"/>.</summary>
    internal readonly ref struct Hooks
    {
        private readonly unsafe spa_hook_list* _list;

        /// <safety>The list stays valid during the walk.</safety>
        internal unsafe Hooks(spa_hook_list* list)
        {
            unsafe
            {
                _list = list;
            }
        }

        public Enumerator GetEnumerator()
        {
            unsafe
            {
                return new Enumerator(_list);
            }
        }
    }

    /// <summary>Walks a list whose current hook may be unlinked.</summary>
    internal ref struct Enumerator
    {
        private readonly unsafe spa_list* _end;
        private unsafe spa_list* _next;

        /// <safety>The list stays valid during the walk.</safety>
        internal unsafe Enumerator(spa_hook_list* list)
        {
            unsafe
            {
                _end = &list->list;
                _next = list->list.next;
            }
        }

        /// <safety>The hook is valid until it is removed.</safety>
        public unsafe spa_hook* Current { get; private set; }

        public bool MoveNext()
        {
            unsafe
            {
                if (_next == _end)
                {
                    return false;
                }

                // The link is the first member of a hook.
                Current = (spa_hook*)_next;
                _next = _next->next;
                return true;
            }
        }
    }
}
