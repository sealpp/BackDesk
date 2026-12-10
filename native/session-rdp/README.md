# Session keepalive binaries

`prebuilt/` holds the loopback RDP keepalive client and its runtime dependencies.
The service uses `backdesk-rdp-session.exe` only to keep an ordinary RDP session
connected (and therefore rendering) while no embedded viewer is attached; the
viewer broker inside the binary is left disabled.

The binary was built from `native/session-rdp/backdesk_rdp_session.cpp` as of
commit a72018c against FreeRDP 3 with OpenSSL 3 runtime binaries. Rebuilding
requires a FreeRDP source and build tree (see the build script at that commit);
the bitmap capture and viewer broker are legacy viewer features that are no
longer part of the product architecture.
