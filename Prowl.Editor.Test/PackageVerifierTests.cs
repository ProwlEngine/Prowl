// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Trait("Category", "Packages")]
public class PackageVerifierTests
{
    /// <summary>
    /// The rules in <see cref="Verifier"/> for the packages in Packages/, which building them does not check. Comparing
    /// them with their release tags is left to CI, as a package being worked on differs from its last release.
    /// </summary>
    [Fact]
    public void RepositoryPackagesFollowTheRules()
        => Assert.Empty(Verifier.Verify(new PackageRepo(RepoPaths.Root), strict: false));
}
