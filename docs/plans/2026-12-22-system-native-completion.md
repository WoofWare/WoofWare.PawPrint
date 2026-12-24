# Implement the rest of `libSystem.Native`

Status: in progress. The survey is the authority on what is left; run it with
`dotnet test --filter "Name~survey" --logger "console;verbosity=detailed"`. This document says what each group of
missing entry points needs, in what order to take them, and which choices are not made yet.

Measured 2026-12-22 on `c61d09bb1`, against WoofWare.PosixKernel 0.1.451. The shim is the C in
`src/native/libs/System.Native` of the pinned runtime source.

## How much is missing

| pack | implemented | missing |
| --- | --- | --- |
| .NET 10, linux-x64 | 120 | 92 |
| .NET 10, osx-arm64 | 116 | 102 |
| .NET 11, linux-x64 | 123 | 114 |
| .NET 11, osx-arm64 | 116 | 113 |

Together they name 132 distinct entry points. The target is all four packs; the default platform, Linux, comes first
where a group can be split.

## Rules for each stage

* One group per pull request. A kernel change is a pull request in WoofWare.PosixKernel, a release and a version bump,
  before the PawPrint pull request which uses it.
* The host's own shim is the oracle where it can be called: macOS falsifies the Darwin column locally and CI the Linux
  one. The other column is a table in the test, not a value read back from the implementation.
* Where the answer would be invented, the handler refuses. An entry point which refuses some of its inputs is off the
  survey's list, so a stage states its refusals in its pull request.

## Groups

Names omit the `SystemNative_` prefix. Groups 1 to 3 are done.

### A. PawPrint can answer today

1. **Constants of the platform.** `FcntlCanGetSetPipeSz`, `GetOSArchitecture`, `GetPlatformSIGSTOP`, `MapTcpState`,
   `SysConf`.
2. **The C heap.** `Realloc`, `AlignedRealloc`.
3. **Paths and metadata.** `UTimensat`, `FUTimens`, `LChflags`, `FChflags`, `MkFifo`, and .NET 11's `OpenAt`,
   `MkDirAt`, `UnlinkAt`.
4. **Vectored files.** `PReadV`, `PWriteV`, and .NET 11's `ReadV`, `WriteV`, `ReadFromNonblocking`,
   `WriteToNonblocking`. The first two are done, over the kernel's `preadv` and `pwritev`: one `preadv` is not several
   `pread`s, since another thread could run between them. `ReadV` and `WriteV` need the kernel to gain `readv` and
   `writev`, which unlike the first two can sleep. The other two are the shim's loops over `read` or `write` and `poll`.
5. **libc compositions over system calls the kernel has.** `RealPath`, `MkdTemp`, `MksTemps`, `GetRawSockOpt`,
   `SetRawSockOpt`, `GetBootTimeTicks`, `SetEUid`. Done, but that root's `SetEUid` to another user
   is refused on Darwin, where the kernel holds no process whose real, effective and saved IDs differ.
6. **Output and formatting.** `Log`, `LogError`, `SNPrintF_1I`, `SNPrintF_1S`. The last two take a `printf` format,
   which the BCL gives only the conversions terminfo strings use. Implement those and refuse the rest.
7. **The console with no terminal.** `GetWindowSize`, `GetControlCharacters`, `StdinReady`, `ReadStdin`,
   `GetSignalForBreak`, `SetSignalForBreak`, `InitializeConsoleBeforeRead`, `UninitializeConsoleAfterRead`,
   `UninitializeTerminal`, `SetKeypadXmit`, `SetTerminalInvalidationHandler`, `ConfigureTerminalForChildProcess`. The
   kernel models no terminal, so `tcgetattr` and `ioctl` fail, but the shim keeps state of its own
   (`g_signalForBreak`, `g_reading`, the terminal callback) which a guest can read back.

### B. The kernel needs a change first

8. **Layouts.** `GetDeviceIdentifiers` and `MkNod` need the layout of `dev_t`, which the kernel states
   (`DeviceNumber`) but does not publish. `GetDomainSocketSizes` needs `struct sockaddr_un`'s, and
   `GetControlMessageBufferSize` needs `CMSG_SPACE` and the two packet-information structs. `SysConf`
   refuses `_SC_CLK_TCK` until the kernel states the rate. `SocketOptionPal.maxLingerSeconds` should then read it too.
9. **Files.** `FSync`, `Sync`, `FAllocate`, `LockFileRegion`, `FcntlGetPipeSz`, `FcntlSetPipeSz`, `SendFile`.
10. **Identity of the machine and process.** `GetUnixVersion` (`utsname.version`), `GetDomainName`, `GetSid`,
    `GetPriority`, `SetPriority`, `SchedGetAffinity`, `SchedSetAffinity`, `GetRLimit`, `SetRLimit`, `GetPeerID`.
11. **Mounts.** `GetAllMountPoints`, `GetSpaceInfoForMountPoint`, `GetFileSystemTypeNameForMountPoint`.
12. **Sockets.** `GetSocketType` (Linux's shim asks for `SO_DOMAIN`, `SO_TYPE`, `SO_PROTOCOL` and `SO_ACCEPTCONN`, and
    Darwin's makes one `proc_pidfdinfo`), `ReceiveMessage`, `TryGetIPPacketInformation`, `ReceiveSocketError`,
    `Select`, `SetSendTimeout`, `SetReceiveTimeout`, `GetAtOutOfBandMark`, the four multicast options, `Connectx`.
13. **Children.** `WaitIdAnyExitedNoHangNoWait`, `WaitPidExitedNoHang`. These wait for the kernel's `fork` and `wait`,
    which are already being worked on there.

### C. A design choice comes first

14. **Users and groups.** `GetPwUidR`, `GetPwNamR`, `GetGroupList`, `GetGroupName`. Either (a) read `/etc/passwd` and
    `/etc/group` from the emulated filesystem, as glibc's `files` service does, or (b) state the users in
    `KernelConfig`. In (a) a guest which reads the file itself sees the same answer, and there is one copy of the
    truth; but Darwin asks Directory Services, not the file, so Darwin needs (b) whatever Linux does.
15. **Mapped memory.** `MMap`, `MUnmap`, `MSync`, `MAdvise`, `MemfdCreate`, `IsMemfdSupported`, `ShmOpen`, `ShmUnlink`.
    The kernel leaves `mmap` to its client. A private anonymous mapping can be a native block. A shared file mapping
    must alias the file's bytes, so either interpreter memory learns to be backed by an inode, or shared file mappings
    are refused.
16. **The network's description.** `EnumerateInterfaceAddresses`, `GetNetworkInterfaces`, `InterfaceNameToIndex`,
    `CreateNetworkChangeListenerSocket`, `ReadEvents`, and Darwin's statistics, connection and gateway calls. The
    kernel routes over loopback and has no list of interfaces to report.
17. **Name resolution.** `GetHostEntryForName`, `FreeHostEntry`, `GetNameInfo`. As for users: `/etc/hosts` in the
    emulated filesystem, or configuration. A name neither answers needs DNS, which is to be refused.
18. **Dynamic loading.** `GetDefaultSearchOrderPseudoHandle`, and .NET 11's `LoadLibrary`, `GetProcAddress`,
    `FreeLibrary`, `GetLoadLibraryError`. What a guest may learn about the native libraries PawPrint replaces.
19. **Darwin's Objective-C runtime.** `CreateAutoreleasePool`, `DrainAutoreleasePool`, `SearchPath`.
20. **.NET 11's cross-process mutex.** The nine `LowLevelCrossProcessMutex_*`, which are a robust process-shared
    `pthread_mutex_t` in a shared mapping, so they come after 15.

## Order

A in the order listed, then B with the kernel changes batched so that one release serves several stages. The choices in
C go to Patrick before any of its code is written.
