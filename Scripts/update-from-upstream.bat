@echo off
setlocal
REM Brings the original author's latest changes into the custom branch.
REM   develop  mirrors the author's repository (the "upstream" remote) and never holds local commits.
REM   custom   is the author's code plus local changes, and is the branch to build and run.

cd /d "%~dp0.."

git diff --quiet
if errorlevel 1 goto :Uncommitted
git diff --cached --quiet
if errorlevel 1 goto :Uncommitted

git fetch upstream
if errorlevel 1 exit /b 1

git checkout develop
if errorlevel 1 exit /b 1

REM Fast-forward only: this fails, rather than merging, if develop ever picked up a local commit.
git merge --ff-only upstream/develop
if errorlevel 1 goto :DevelopDiverged

git push origin develop
if errorlevel 1 goto :BackToCustom

git checkout custom
if errorlevel 1 exit /b 1

git merge develop
if errorlevel 1 goto :Conflicts

echo.
echo custom now includes the author's latest changes.
echo Rebuild with: dotnet build src\Timelapse\Timelapse.csproj -c Release
echo Then publish the result with: git push
exit /b 0

:Uncommitted
echo You have uncommitted changes. Commit or stash them, then run this again.
exit /b 1

:DevelopDiverged
echo develop contains commits that are not in the author's repository, so it was left alone.
git checkout custom
exit /b 1

:BackToCustom
echo Could not push develop to your fork.
git checkout custom
exit /b 1

:Conflicts
echo.
echo The author's changes conflict with yours. Fix the files listed above, then run:
echo     git add -A
echo     git commit
exit /b 1
