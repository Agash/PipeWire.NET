using System.Runtime.CompilerServices;

// As the core assembly, whose generated code says the same. This one gives the core's function pointer types methods of
// its own, and those carry C's bool, which is blittable only under this attribute. Without it the runtime refuses such
// a callback when native code calls it, before the method starts, and unwinds through the native frame past its cleanup:
// through pw_loop_locked that was the unlock of the loop's mutex.
[assembly: DisableRuntimeMarshalling]
