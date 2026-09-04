/* Excerpt of Firebird's src/include/gen/iberror.h, keeping only the codes
   fb_restore/isc.py names. Upstream: https://github.com/FirebirdSQL/firebird
   (master, include/gen/iberror.h). Verify by eye once; tests/test_errors.py
   then keeps fb_restore/isc.py from drifting away from it.

   The three marked (*) still have to be confirmed against a live server — see
   the live checklist. Nothing but the wording of a message depends on them:
   connection loss and authentication are already caught by SQLSTATE 08/28. */

#define isc_bug_check                      335544333L
#define isc_db_corrupt                     335544335L
#define isc_deadlock                       335544336L
#define isc_io_error                       335544344L
#define isc_lock_conflict                  335544345L
#define isc_no_dup                         335544349L
#define isc_no_meta_update                 335544351L
#define isc_no_priv                        335544352L
#define isc_read_only_trans                335544361L
#define isc_unavailable                    335544375L
#define isc_random                         335544382L
#define isc_sqlerr                         335544436L
#define isc_obj_in_use                     335544453L
#define isc_login                          335544472L   /* (*) */
#define isc_dsql_error                     335544569L
#define isc_network_error                  335544721L   /* (*) */
#define isc_shutdown                       335544741L   /* (*) */
#define isc_att_shutdown                   335544856L   /* (*) */
