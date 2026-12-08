// SPDX-License-Identifier: GPL-3.0-only
#pragma once
#include "../../ff-platform/windows.h"
#include <cstdio>
using LONG = int32_t;
using BYTE = uint8_t;
using WORD = uint16_t;
inline LONG InterlockedIncrement(volatile LONG* p) { return __atomic_add_fetch(p, 1, __ATOMIC_SEQ_CST); }
template<class T> T compare_exchange(volatile T* p, T next, T old) {
    __atomic_compare_exchange_n(p, &old, next, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST);
    return old;
}
inline LONG InterlockedCompareExchange(volatile LONG* p, LONG next, LONG old) { return compare_exchange(p, next, old); }
inline void* InterlockedCompareExchangePointer(void* volatile* p, void* next, void* old) { return compare_exchange(p, next, old); }
// Compile-only PE declarations. This test does not load modules.
struct IMAGE_DOS_HEADER { WORD e_magic; BYTE reserved[58]; LONG e_lfanew; };
struct IMAGE_DATA_DIRECTORY { uint32_t VirtualAddress, Size; };
struct IMAGE_NT_HEADERS64 { uint32_t Signature; BYTE fileHeader[20]; struct { BYTE fields[112]; IMAGE_DATA_DIRECTORY DataDirectory[16]; } OptionalHeader; };
struct IMAGE_EXPORT_DIRECTORY { BYTE fields[24]; uint32_t NumberOfNames, AddressOfFunctions, AddressOfNames, AddressOfNameOrdinals; };
constexpr unsigned IMAGE_DOS_SIGNATURE=0x5a4d, IMAGE_NT_SIGNATURE=0x4550, IMAGE_DIRECTORY_ENTRY_EXPORT=0;
void* GetProcAddress(HMODULE, const char*);
constexpr size_t _TRUNCATE = static_cast<size_t>(-1);
int _snprintf_s(char*, size_t, size_t, const char*, ...);
int fopen_s(FILE**, const char*, const char*);
int strncpy_s(char*, size_t, const char*, size_t);
