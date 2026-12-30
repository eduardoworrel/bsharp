// SQLite for lib/System/Data/Sqlite.bs. Handles travel as int64_t; the caller lets one task at a time use a connection.
#include "bsio.h"
#include <sqlite3.h>
#include <stdlib.h>
#include <string.h>

#define DB(h) ((sqlite3*)(intptr_t)(h))
#define ST(h) ((sqlite3_stmt*)(intptr_t)(h))

static bs_str text_of(const char* s, int64_t n) { return bs_string_new(s ? s : "", s ? n : 0); }

// Another connection has the file: waits in a way that other tasks can run and that cancelling ends.
static int busy(void* limit_ms, int tries) {
    static const int wait[] = { 1, 2, 5, 10, 15, 20, 25, 25, 25, 50, 50, 100 };
    int64_t total = 0;
    int n = sizeof wait / sizeof *wait;
    for (int i = 0; i < tries; i++) total += wait[i < n ? i : n - 1];
    if (total >= (int64_t)(intptr_t)limit_ms) return 0;
    return bs_sleep((int64_t)wait[tries < n ? tries : n - 1] * 1000000);
}

int32_t bsql_open(bs_str path, int32_t flags, int64_t busy_ms, int64_t* db) {
    char* name = malloc((size_t)path.len + 1);
    memcpy(name, path.p, (size_t)path.len);
    name[path.len] = 0;
    sqlite3* h = NULL;
    int rc = sqlite3_open_v2(name, &h, flags, NULL);
    free(name);
    *db = (intptr_t)h;
    if (!h) return SQLITE_NOMEM;
    sqlite3_extended_result_codes(h, 1);
    sqlite3_busy_handler(h, busy, (void*)(intptr_t)busy_ms);
    return rc ? sqlite3_extended_errcode(h) : 0;
}
void bsql_close(int64_t db) { sqlite3_close_v2(DB(db)); }
bs_str bsql_message(int64_t db) { const char* m = sqlite3_errmsg(DB(db)); return text_of(m, (int64_t)strlen(m)); }
int32_t bsql_error_at(int64_t db) { return sqlite3_error_offset(DB(db)); }
int64_t bsql_changes(int64_t db) { return sqlite3_changes64(DB(db)); }
int64_t bsql_last_id(int64_t db) { return sqlite3_last_insert_rowid(DB(db)); }
bool bsql_in_transaction(int64_t db) { return !sqlite3_get_autocommit(DB(db)); }

// Prepares the statement that starts at `start`; `next` is where the following one would. A stmt of 0 means only spaces were left.
int32_t bsql_prepare(int64_t db, bs_str sql, int32_t start, int64_t* stmt, int32_t* next) {
    sqlite3_stmt* s = NULL;
    const char* tail = NULL;
    // SQLite reads to a zero or to the length given, and `sql` has no zero of its own.
    int rc = sqlite3_prepare_v3(DB(db), sql.p + start, sql.len - start, 0, &s, &tail);
    *stmt = (intptr_t)s;
    *next = tail ? (int32_t)(tail - sql.p) : sql.len;
    return rc;
}
void bsql_finalize(int64_t s) { sqlite3_finalize(ST(s)); }
int32_t bsql_parameters(int64_t s) { return sqlite3_bind_parameter_count(ST(s)); }
int32_t bsql_bind_null(int64_t s, int32_t i) { return sqlite3_bind_null(ST(s), i); }
int32_t bsql_bind_int(int64_t s, int32_t i, int64_t v) { return sqlite3_bind_int64(ST(s), i, v); }
int32_t bsql_bind_float(int64_t s, int32_t i, double v) { return sqlite3_bind_double(ST(s), i, v); }
int32_t bsql_bind_text(int64_t s, int32_t i, bs_str v) { return sqlite3_bind_text(ST(s), i, v.len ? v.p : "", v.len, SQLITE_TRANSIENT); }
int32_t bsql_bind_blob(int64_t s, int32_t i, bsio_bytes v) { return sqlite3_bind_blob64(ST(s), i, v.len ? (void*)v.p : "", (sqlite3_uint64)v.len, SQLITE_TRANSIENT); }

int32_t bsql_step(int64_t s) { return sqlite3_step(ST(s)); }
int32_t bsql_columns(int64_t s) { return sqlite3_column_count(ST(s)); }
bs_str bsql_name(int64_t s, int32_t i) { const char* n = sqlite3_column_name(ST(s), i); return text_of(n, n ? (int64_t)strlen(n) : 0); }
int32_t bsql_type(int64_t s, int32_t i) { return sqlite3_column_type(ST(s), i); }
int64_t bsql_int(int64_t s, int32_t i) { return sqlite3_column_int64(ST(s), i); }
double bsql_float(int64_t s, int32_t i) { return sqlite3_column_double(ST(s), i); }
bs_str bsql_text(int64_t s, int32_t i) { const char* t = (const char*)sqlite3_column_text(ST(s), i); return text_of(t, sqlite3_column_bytes(ST(s), i)); }
int32_t bsql_bytes(int64_t s, int32_t i) { return sqlite3_column_bytes(ST(s), i); }
void bsql_blob(int64_t s, int32_t i, bsio_bytes* to) { const void* p = sqlite3_column_blob(ST(s), i); if (p && to->len) memcpy(to->p, p, (size_t)to->len); }
