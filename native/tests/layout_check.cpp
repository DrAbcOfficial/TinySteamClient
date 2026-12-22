// layout_check.cpp - holds the interface classes of include/steamworks.h against their vtable
// layouts, slot by slot. tests/layouts.h names the method of each slot; here every class is
// checked to declare that method in that slot, and to declare nothing behind the last.
//
// Built as tinysteam_layout_check and run by ctest (layout_check) with every build of the native
// half, on every platform; it needs no SDK. The program lists what differs and fails if anything
// does; printing one line means they agree.

#include <cstdio>

#include "layouts.h"
#include "steamworks.h"
#include "vtable_slot.h"

namespace
{

template<size_t N>
bool checkLayout(const char* interface, const char* const (&names)[N], const Encoding (&methods)[N], const Encoding& end)
{
    bool agreed = true;
    for (size_t i = 0; i < N; ++i)
    {
        const size_t at = slot(methods[i]);
        if (at != i)
        {
            std::printf("%s::%s is vtable slot %zu in steamworks.h, %zu in its layout\n",
                        interface, names[i], at, i);
            agreed = false;
        }
    }

    const size_t count = slot(end);
    if (count != N)
    {
        std::printf("%s has %zu methods in steamworks.h, %zu slots in its layout\n", interface, count, N);
        agreed = false;
    }
    return agreed;
}

// One method more than the interface has: its slot is the number of the interface's own methods.
#define END(Interface, List) struct Interface##End : Interface { virtual void end() = 0; };
TINYSTEAM_LAYOUTS(END)

#define SLOT(Method) encode(&Current::Method),
#define NAME(Method) #Method,

// The methods' pointers in the order of the list, their names, and where a method behind the last
// would land.
#define CHECK(Interface, List)                                                                       \
    [&] {                                                                                            \
        using Current = Interface;                                                                   \
        const Encoding slots[] = {List(SLOT)};                                                       \
        const char* const names[] = {List(NAME)};                                                    \
        return checkLayout(#Interface, names, slots, encode(&Interface##End::end));                  \
    }()

} // namespace

int main()
{
    if (slot(encode(&ISteamClientEnd::end)) == noSlot)
    {
        std::puts("this compiler does not name vtable slots in pointers to member functions as this check reads them");
        return 2;
    }

    bool agreed = true;
#define ONE(Interface, List) agreed = CHECK(Interface, List) && agreed;
    TINYSTEAM_LAYOUTS(ONE)

    if (agreed)
        std::puts("steamworks.h matches the vtable layouts of tests/layouts.h");
    return agreed ? 0 : 1;
}
