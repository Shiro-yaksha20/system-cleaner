# Release Process

1. Ensure the working tree is clean and up to date with `origin/master`.
2. Update `CHANGELOG.md` with user-facing changes and set `<Version>` in `SystemCleaner.App/SystemCleaner.App.csproj`.
3. Run quality gates:
   - `dotnet restore SystemCleaner.sln`
   - `dotnet format SystemCleaner.sln`
   - `dotnet build SystemCleaner.sln -c Release`
   - `dotnet test SystemCleaner.sln -c Release`
   - `dotnet publish SystemCleaner.App/SystemCleaner.App.csproj -c Release -r win-x64 --self-contained false -o publish`
4. Sign release binaries (Authenticode) once certificates are available.
5. Merge into `master`. The `release.yml` workflow sees that this version has no release yet, runs the tests, builds the app, and publishes `SystemCleaner-win-x64.zip` with its tag. The notes come from that version's section in `CHANGELOG.md`. A version that is already released is not released again.
