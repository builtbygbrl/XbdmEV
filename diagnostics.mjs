// Each entry is a complete, fixed query. Several of these verbs are setters
// when given arguments, so callers can never append arguments to them.
export const diagnostics = [
  ['xbox_console_name', 'dbgname', 'Read the Xbox debug name.'],
  ['xbox_console_type', 'consoletype', 'Read the console type reported by XBDM.'],
  ['xbox_monitor_version', 'dmversion', 'Read the debug monitor version.'],
  ['xbox_console_features', 'consolefeatures', 'Read the console feature flags reported by the monitor.'],
  ['xbox_console_time', 'systime', 'Read the current console clock in the native XBDM representation.'],
  ['xbox_title_address', 'altaddr', 'Read the alternate network address for the running title.'],
  ['xbox_network_addresses', 'getnetaddrs', 'Read the network addresses reported by the console.'],
  ['xbox_socket_info', 'getsockinfo', 'Read the console socket status records reported by XBDM.'],
  ['xbox_running_title', 'xbeinfo running', 'Read the currently running executable information.'],
  ['xbox_process_id', 'getpid', 'Read the active title process ID.'],
  ['xbox_thread_ids', 'threads', 'List the thread IDs reported by the monitor.'],
  ['xbox_console_memory', 'consolemem', 'Read the console memory configuration.'],
  ['xbox_debug_memory_size', 'debugmemsize', 'Read the amount of memory reserved for debugging.'],
  ['xbox_dump_mode', 'dumpmode', 'Read the configured crash reporting mode.'],
  ['xbox_dump_settings', 'dumpsettings', 'Read the current crash report settings.'],
  ['xbox_performance_counters', 'pclist', 'List performance counters advertised by the monitor.'],
];
