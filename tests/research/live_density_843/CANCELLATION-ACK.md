# Provider cancellation acknowledgment control

The unchanged early Windows boundary run failed `Provider did not observe
cancellation.` Both unchanged arms of the later pair passed. The earlier
failure remains part of the record; this test does not classify its cause.

The test now waits separately, up to two seconds, for the synthetic provider
to catch its own token cancellation. A zero in-flight lookup count cannot
serve as this acknowledgment. The original caller cancellations, one shared
request, zero indexed work and provider counter assertions remain. This is
a test-only patch; runtime behavior and release limits are unchanged.
