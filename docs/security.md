# Security updates

- **Every pull request and master build** is scanned with [Trivy](https://trivy.dev): the NuGet dependencies, the Dockerfiles and Helm chart, secrets, and both images. Fixable HIGH or CRITICAL vulnerabilities fail the build, and the results appear in the repository's *Security* tab. A vulnerable NuGet package also fails `dotnet build` (NuGet audit).
- **Every day** the published images are scanned again. If `:edge` has a fixable HIGH/CRITICAL finding it is rebuilt from scratch, which pulls in the fixed base image and OS packages (the Dockerfiles upgrade packages at build time). For a release (`:latest`) the scan opens an issue listing what to upgrade; a new patch release fixes it, and the issue closes itself when the scan is clean.
- **Pinning a version?** Follow the releases, or use `edge` to get rebuilt images automatically.
