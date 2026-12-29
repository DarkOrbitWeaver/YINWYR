using Xunit;

// AccountAvailability's Debug override is process-wide static state. Running test
// classes in parallel would let one fixture's capability setting race another's
// gate assertions, so serialize the suite. Release gates are compile-time constants
// and are unaffected; this only removes a latent cross-test race.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
