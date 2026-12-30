// Windows locks for Mbed TLS. The functions are in bscrypto.c.
#pragma once
#include <windows.h>
typedef SRWLOCK mbedtls_platform_mutex_t;
typedef CONDITION_VARIABLE mbedtls_platform_condition_variable_t;
