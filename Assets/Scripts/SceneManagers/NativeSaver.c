#ifdef _WIN32
#    define NOINLINE __declspec(noinline)
#else
#    define NOINLINE __attribute__((noinline))
#endif

// INTENTIONAL: the score buffer is an invalid address, so save_score_to_disk crashes on
// purpose to demo native crash capture. It is read through a volatile so the compiler
// can't fold it into the caller.
static char *volatile score_buffer = (char*)0x1;

NOINLINE static char *open_score_buffer(void)
{
    return score_buffer;
}

// Calls a function before the bad write, so save_score_to_disk sets up a stack frame of
// its own. Stack walks then keep its callers on every platform.
// The Sentry projects' fingerprint rule matches this function's name (CONTRIBUTING.md).
NOINLINE void save_score_to_disk(int score)
{
    volatile char *buffer = open_score_buffer();
    *buffer = (char)score;
}
