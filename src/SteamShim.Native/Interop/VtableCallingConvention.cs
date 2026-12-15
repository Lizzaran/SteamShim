// Calling convention of the vtable stubs: the real 32-bit steamclient serves
// its vtables with THISCALL ( self in ECX ), the 64-bit client and all
// flat API exports are cdecl. The generated tables and the legacy vtable
// stubs follow that via STEAMSHIM_X86; everything under a cdecl contract
// ( flat API, our own module and loader exports ) keeps CallConvCdecl.
#if STEAMSHIM_X86
global using STEAMSHIM_CONV = System.Runtime.CompilerServices.CallConvThiscall;
#else
global using STEAMSHIM_CONV = System.Runtime.CompilerServices.CallConvCdecl;
#endif
