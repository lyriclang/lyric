/* Time: a thin wrapper of the system's clocks. */
#ifndef LYR_TIME_H
#define LYR_TIME_H

#include "lyr/export.h"

#include <stdint.h>

/* Nanoseconds on a clock that only moves forward, from an unspecified start: for intervals and
 * deadlines — a timer, a timeout — never for the time of day. */
LYR_RT_API int64_t lyr_clock_monotonic_ns(void);

/* Nanoseconds since 1970-01-01T00:00:00Z on the system's wall clock (the
 * time of an Instant): the time of day, which the system may set back — never for an interval.
 * Leap seconds are not counted, as POSIX time does not count them. */
LYR_RT_API int64_t lyr_clock_realtime_ns(void);

/* The rule of the system's own time zone, where the system keeps it in no file (Windows), for
 * std.time's Zone.local(). Writes eleven numbers into `into` and answers 11: the offset east of
 * UTC of standard and of daylight time in seconds, whether the clocks change at all, then the
 * switch to daylight time and the switch back, each as month, week of the month (5 the last),
 * weekday (0 Sunday) and seconds of the local day. A switch the system gives for this year only
 * has week 0 and the day of the month in place of the weekday. Answers 0 elsewhere, where `n` is
 * too small, or where the system does not say. */
LYR_RT_API int64_t lyr_time_local_rule(int64_t *into, int64_t n);

#endif
