# rm_video native GDExtension

The Windows DLL and Ubuntu 24.04 SO are Release builds of the [in-tree native extension](../../../RmClient.Native/rm_video). [prebuilt.json](prebuilt.json) records the CustomClient commit for the native sources and the SHA-256 of each library, dependency lock and relink kit. The original source import came from `PnX-HKUSTGZ/rm_udp_streamer` at `1bbcfaa9e503d32b7279c2d7a409e987eda12236`.

The client calls `RmVideoSession` and `RmVideoSurface` through `scripts/Video/VideoLink.cs`. The [standalone receiver](../../../RmClient.Native/tests/godot_receiver) uses the same addon. Distribute the [matching relink kit](redistribution/README.md) with each prebuilt library.
