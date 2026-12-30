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
5. Create a version tag: `git tag vX.Y.Z`
6. Push changes and tag: `git push origin master --follow-tags`
7. The `release.yml` workflow builds the app and puts `SystemCleaner-win-x64.zip` on a new GitHub release.
8. Draft release notes summarizing highlights, bug fixes, known issues, and VirusTotal quota considerations.
