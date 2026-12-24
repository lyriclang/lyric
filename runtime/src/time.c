/* The system's clocks (lyr/time.h): the monotonic one and the wall clock. */
#ifndef _WIN32
#define _POSIX_C_SOURCE 200809L
#endif

#include "lyr/time.h"

#ifdef _WIN32
#include <windows.h>

int64_t lyr_clock_monotonic_ns(void) {
    LARGE_INTEGER frequency, now;
    QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&now);
    /* Whole seconds and the rest apart, so the product never overflows. */
    int64_t seconds = now.QuadPart / frequency.QuadPart;
    int64_t rest = now.QuadPart % frequency.QuadPart;
    return seconds * INT64_C(1000000000) + rest * INT64_C(1000000000) / frequency.QuadPart;
}

/* 100-nanosecond intervals since 1601-01-01T00:00:00Z, the system's finest (Windows 8 and later);
 * 1970 lies 11644473600 seconds after 1601. */
int64_t lyr_clock_realtime_ns(void) {
    FILETIME now;
    GetSystemTimePreciseAsFileTime(&now);
    uint64_t ticks = ((uint64_t)now.dwHighDateTime << 32) | now.dwLowDateTime;
    return ((int64_t)ticks - INT64_C(116444736000000000)) * 100;
}

/* One switch of TIME_ZONE_INFORMATION as four numbers. */
static void switch_of(const SYSTEMTIME *date, int64_t *into) {
    into[0] = date->wMonth;
    into[1] = date->wYear == 0 ? date->wDay : 0;
    into[2] = date->wYear == 0 ? date->wDayOfWeek : date->wDay;
    /* 23:59:59.999 is how the system writes a change at midnight. */
    into[3] = date->wHour * 3600 + date->wMinute * 60 + date->wSecond + (date->wMilliseconds >= 999 ? 1 : 0);
}

int64_t lyr_time_local_rule(int64_t *into, int64_t n) {
    DYNAMIC_TIME_ZONE_INFORMATION system;
    TIME_ZONE_INFORMATION zone;
    SYSTEMTIME now;
    if (n < 11 || GetDynamicTimeZoneInformation(&system) == TIME_ZONE_ID_INVALID) {
        return 0;
    }
    GetSystemTime(&now);
    if (!GetTimeZoneInformationForYear(now.wYear, &system, &zone)) {
        return 0;
    }
    /* "Adjust for daylight saving time automatically" switched off: standard time all year. */
    int changes = !system.DynamicDaylightTimeDisabled && zone.StandardDate.wMonth != 0
        && zone.DaylightDate.wMonth != 0;
    /* The system counts minutes west of UTC, std.time seconds east of it. */
    into[0] = -(int64_t)(zone.Bias + zone.StandardBias) * 60;
    into[1] = -(int64_t)(zone.Bias + zone.DaylightBias) * 60;
    into[2] = changes;
    switch_of(&zone.DaylightDate, into + 3);
    switch_of(&zone.StandardDate, into + 7);
    return 11;
}
#else
#include <time.h>

int64_t lyr_clock_monotonic_ns(void) {
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * INT64_C(1000000000) + now.tv_nsec;
}

int64_t lyr_clock_realtime_ns(void) {
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    return (int64_t)now.tv_sec * INT64_C(1000000000) + now.tv_nsec;
}

int64_t lyr_time_local_rule(int64_t *into, int64_t n) {
    (void)into;
    (void)n;
    return 0;
}
#endif
