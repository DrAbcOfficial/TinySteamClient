// vtable_slot.h - the vtable slot a pointer to a virtual member function names, on the compilers
// the library and its checks are built with.
//
// Shared by tests/layout_check.cpp and tests/steamworks_check.cpp.

#ifndef TINYSTEAM_VTABLE_SLOT_H
#define TINYSTEAM_VTABLE_SLOT_H

#include <cstddef>
#include <cstdint>
#include <cstring>

// A pointer to a virtual member function, as bytes.
struct Encoding
{
    uintptr_t word[2];
};

template<class R, class C, class... A>
Encoding encode(R (C::*method)(A...)) noexcept
{
    static_assert(sizeof(method) <= sizeof(Encoding), "a pointer to a member function is larger than expected");
    Encoding encoding = {{0, 0}};
    std::memcpy(&encoding, &method, sizeof(method));
    return encoding;
}

// The vtable slot that a pointer to a virtual member function names, or noSlot. The Itanium C++
// ABI (GCC, Clang) keeps the byte offset into the vtable in the pointer, plus one. MSVC keeps the
// address of a thunk instead, and its jump tells the slot: "mov rax,[rcx]; jmp [rax+slot*8]" on x64
// (48 8B 01 FF ..) and "mov eax,[ecx]; jmp [eax+slot*4]" on x86 (8B 01 FF ..), where the pointer
// is the four bytes of that address and nothing else.
const size_t noSlot = static_cast<size_t>(-1);

inline size_t slot(const Encoding& encoding)
{
#ifdef _MSC_VER
    if (encoding.word[0] == 0)
        return noSlot;

#if defined(_M_ARM64)
    // MSVC ARM64 vcall thunk:
    //   ldr xR,  [x0]            (0xF9400000 | R)
    //   ldr xR2, [xR, #slot*8]   (0xF9400000 | (slot << 10) | (R << 5) | R2)
    //   br  xR2                  (0xD61F0000 | (R2 << 5))
    const auto* insns = reinterpret_cast<const uint32_t*>(encoding.word[0]);
    const uint32_t insn0 = insns[0];
    const uint32_t insn1 = insns[1];
    const uint32_t insn2 = insns[2];
    if ((insn0 & 0xFFFFFFE0U) != 0xF9400000U)
        return noSlot;
    const uint32_t baseReg = insn0 & 0x1FU;
    if ((insn1 & 0xFFC003E0U) != (0xF9400000U | (baseReg << 5)))
        return noSlot;
    const uint32_t targetReg = insn1 & 0x1FU;
    if (insn2 != (0xD61F0000U | (targetReg << 5)))
        return noSlot;
    return static_cast<size_t>((insn1 >> 10) & 0xFFFU);
#else
    const auto* code = reinterpret_cast<const unsigned char*>(encoding.word[0]);
    int jump = 0;
    if (code[0] == 0x48 && code[1] == 0x8B && code[2] == 0x01 && code[3] == 0xFF)
        jump = 4;    // x64: mov rax,[rcx]; jmp ...
    else if (code[0] == 0x8B && code[1] == 0x01 && code[2] == 0xFF)
        jump = 3;    // x86: mov eax,[ecx]; jmp ...
    else
        return noSlot;

    if (code[jump] == 0x20)  // jmp [rax]
        return 0;
    if (code[jump] == 0x60)  // jmp [rax+disp8]
    {
        const auto disp = static_cast<signed char>(code[jump + 1]);
        return disp >= 0 ? static_cast<size_t>(disp) / sizeof(void*) : noSlot;
    }
    if (code[jump] == 0xA0)  // jmp [rax+disp32]
    {
        const uint32_t raw = static_cast<uint32_t>(code[jump + 1])
            | (static_cast<uint32_t>(code[jump + 2]) << 8)
            | (static_cast<uint32_t>(code[jump + 3]) << 16)
            | (static_cast<uint32_t>(code[jump + 4]) << 24);
        const auto disp = static_cast<int32_t>(raw);
        return disp >= 0 ? static_cast<size_t>(disp) / sizeof(void*) : noSlot;
    }
    return noSlot;
#endif
#elif defined(__GNUG__) || defined(__clang__)
#if defined(__aarch64__) || defined(__arm__)
    // ARM / AArch64 C++ ABI: the low bit of word[1] marks a virtual member function and word[0]
    // holds the exact byte offset into the vtable.
    if ((encoding.word[1] & 1U) == 0 || encoding.word[0] % sizeof(void*) != 0)
        return noSlot;
    return encoding.word[0] / sizeof(void*);
#else
    // Generic Itanium C++ ABI (x86 / x64): word[0] holds the byte offset into the vtable plus 1.
    if (encoding.word[0] % sizeof(void*) != 1)
        return noSlot;
    return (encoding.word[0] - 1) / sizeof(void*);
#endif
#else
    return noSlot;
#endif
}

#endif
