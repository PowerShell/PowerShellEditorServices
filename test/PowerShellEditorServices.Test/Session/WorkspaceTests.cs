// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.PowerShell.EditorServices.Services;
using Microsoft.PowerShell.EditorServices.Services.TextDocument;
using Xunit;
using Microsoft.PowerShell.EditorServices.Utility;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;
using OmniSharp.Extensions.LanguageServer.Protocol;

namespace PowerShellEditorServices.Test.Session
{
    [Trait("Category", "Workspace")]
    public class WorkspaceTests
    {
        private static readonly Lazy<string> s_lazyDriveLetter = new(() => Path.GetFullPath("\\").Substring(0, 1));

        public static string CurrentDriveLetter => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? s_lazyDriveLetter.Value
            : string.Empty;

        internal static ScriptFile CreateScriptFile(string path) => ScriptFile.Create(path, "", VersionUtils.PSVersion);

        // Remember that LSP does weird stuff to the drive letter, so we have to convert it to a URI
        // and back to ensure that drive letter gets lower cased and everything matches up.
        private static string s_workspacePath =>
        DocumentUri.FromFileSystemPath(Path.GetFullPath("Fixtures/Workspace")).GetFileSystemPath();

        [Fact]
        public void CanResolveWorkspaceRelativePath()
        {
            string workspacePath = "c:/Test/Workspace/";
            ScriptFile testPathInside = CreateScriptFile("c:/Test/Workspace/SubFolder/FilePath.ps1");
            ScriptFile testPathOutside = CreateScriptFile("c:/Test/PeerPath/FilePath.ps1");
            ScriptFile testPathAnotherDrive = CreateScriptFile("z:/TryAndFindMe/FilePath.ps1");

            WorkspaceService workspace = new(NullLoggerFactory.Instance);

            // Test with zero workspace folders
            Assert.Equal(
                testPathOutside.DocumentUri.ToUri().AbsolutePath,
                workspace.GetRelativePath(testPathOutside));

            string expectedInsidePath = "SubFolder/FilePath.ps1";
            string expectedOutsidePath = "../PeerPath/FilePath.ps1";

            // Test with a single workspace folder
            workspace.WorkspaceFolders.Add(new WorkspaceFolder
            {
                Uri = DocumentUri.FromFileSystemPath(workspacePath)
            });

            Assert.Equal(expectedInsidePath, workspace.GetRelativePath(testPathInside));
            Assert.Equal(expectedOutsidePath, workspace.GetRelativePath(testPathOutside));
            Assert.Equal(
                testPathAnotherDrive.DocumentUri.ToUri().AbsolutePath,
                workspace.GetRelativePath(testPathAnotherDrive));

            // Test with two workspace folders
            string anotherWorkspacePath = "c:/Test/AnotherWorkspace/";
            ScriptFile anotherTestPathInside = CreateScriptFile("c:/Test/AnotherWorkspace/DifferentFolder/FilePath.ps1");
            string anotherExpectedInsidePath = "DifferentFolder/FilePath.ps1";

            workspace.WorkspaceFolders.Add(new WorkspaceFolder
            {
                Uri = DocumentUri.FromFileSystemPath(anotherWorkspacePath)
            });

            Assert.Equal(expectedInsidePath, workspace.GetRelativePath(testPathInside));
            Assert.Equal(anotherExpectedInsidePath, workspace.GetRelativePath(anotherTestPathInside));
        }

        internal static WorkspaceService FixturesWorkspace()
        {
            return new WorkspaceService(NullLoggerFactory.Instance)
            {
                WorkspaceFolders =
                {
                    new WorkspaceFolder { Uri = DocumentUri.FromFileSystemPath(s_workspacePath) }
                }
            };
        }

        // Regression test for https://github.com/PowerShell/PowerShellEditorServices/issues/2300:
        // a client that sends a workspace folder without a URI on initialize used to crash the
        // server with a NullReferenceException when the URI was later dereferenced.
        [Fact]
        public void AddWorkspaceFoldersIgnoresNullAndUrilessFolders()
        {
            WorkspaceService workspace = new(NullLoggerFactory.Instance);

            // Null collection is a no-op rather than a throw.
            workspace.AddWorkspaceFolders(null);
            Assert.Empty(workspace.WorkspaceFolders);

            workspace.AddWorkspaceFolders(new[]
            {
                new WorkspaceFolder { Uri = DocumentUri.FromFileSystemPath(s_workspacePath), Name = "valid" },
                new WorkspaceFolder { Name = "missing-uri" },
                null
            });

            WorkspaceFolder folder = Assert.Single(workspace.WorkspaceFolders);
            Assert.Equal("valid", folder.Name);

            // The downstream dereferences that previously threw now succeed.
            Assert.Equal(s_workspacePath, Assert.Single(workspace.WorkspacePaths));
        }

        [Fact]
        public void HasDefaultForWorkspacePaths()
        {
            WorkspaceService workspace = FixturesWorkspace();
            string workspacePath = Assert.Single(workspace.WorkspacePaths);
            Assert.Equal(s_workspacePath, workspacePath);
            // We shouldn't assume an initial working directory since none was given.
            Assert.Null(workspace.InitialWorkingDirectory);
        }

        // These are the default values for the EnumeratePSFiles() method
        // in Microsoft.PowerShell.EditorServices.Workspace class
        private static readonly string[] s_defaultExcludeGlobs = Array.Empty<string>();
        private static readonly string[] s_defaultIncludeGlobs = new[] { "**/*" };
        private const int s_defaultMaxDepth = 64;
        private const bool s_defaultIgnoreReparsePoints = false;

        internal static List<string> ExecuteEnumeratePSFiles(
            WorkspaceService workspace,
            string[] excludeGlobs,
            string[] includeGlobs,
            int maxDepth,
            bool ignoreReparsePoints)
        {
            List<string> fileList = new(workspace.EnumeratePSFiles(
                excludeGlobs: excludeGlobs,
                includeGlobs: includeGlobs,
                maxDepth: maxDepth,
                ignoreReparsePoints: ignoreReparsePoints
            ));

            // Assume order is not important from EnumeratePSFiles and sort the array so we can use
            // deterministic asserts
            fileList.Sort();
            return fileList;
        }

        [Fact]
        public void CanRecurseDirectoryTree()
        {
            WorkspaceService workspace = FixturesWorkspace();
            List<string> actual = ExecuteEnumeratePSFiles(
                workspace: workspace,
                excludeGlobs: s_defaultExcludeGlobs,
                includeGlobs: s_defaultIncludeGlobs,
                maxDepth: s_defaultMaxDepth,
                ignoreReparsePoints: s_defaultIgnoreReparsePoints
            );

            List<string> expected = new()
            {
                Path.Combine(s_workspacePath, "nested", "donotfind.ps1"),
                Path.Combine(s_workspacePath, "nested", "nestedmodule.psd1"),
                Path.Combine(s_workspacePath, "nested", "nestedmodule.psm1"),
                Path.Combine(s_workspacePath, "rootfile.ps1")
            };

            // .NET Core doesn't appear to use the same three letter pattern matching rule although the docs
            // suggest it should be find the '.ps1xml' files because we search for the pattern '*.ps1'
            // ref https://docs.microsoft.com/en-us/dotnet/api/system.io.directory.getfiles?view=netcore-2.1#System_IO_Directory_GetFiles_System_String_System_String_System_IO_EnumerationOptions_
            if (RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework"))
            {
                expected.Insert(3, Path.Combine(s_workspacePath, "other", "other.ps1xml"));
            }

            Assert.Equal(expected, actual);
        }

        [Fact]
        public void CanRecurseDirectoryTreeWithLimit()
        {
            WorkspaceService workspace = FixturesWorkspace();
            List<string> actual = ExecuteEnumeratePSFiles(
                workspace: workspace,
                excludeGlobs: s_defaultExcludeGlobs,
                includeGlobs: s_defaultIncludeGlobs,
                maxDepth: 1,
                ignoreReparsePoints: s_defaultIgnoreReparsePoints
            );
            Assert.Equal(new[] { Path.Combine(s_workspacePath, "rootfile.ps1") }, actual);
        }

        [Fact]
        public void CanRecurseDirectoryTreeWithGlobs()
        {
            WorkspaceService workspace = FixturesWorkspace();
            List<string> actual = ExecuteEnumeratePSFiles(
                workspace: workspace,
                excludeGlobs: new[] { "**/donotfind*" },          // Exclude any files starting with donotfind
                includeGlobs: new[] { "**/*.ps1", "**/*.psd1" }, // Only include PS1 and PSD1 files
                maxDepth: s_defaultMaxDepth,
                ignoreReparsePoints: s_defaultIgnoreReparsePoints
            );

            Assert.Equal(new[] {
                    Path.Combine(s_workspacePath, "nested", "nestedmodule.psd1"),
                    Path.Combine(s_workspacePath, "rootfile.ps1")
                }, actual);
        }

#if CoreCLR
        // Regression test for https://github.com/PowerShell/PowerShellEditorServices/issues/2345:
        // workspace scanning followed directory symlinks into loops (the same file
        // indexed dozens of times under ever-longer paths) and out of the workspace
        // (scripts in a sibling directory indexed as workspace files).
        private static string CreateSymlinkLoopFixture(out string workspacePath, out string insideFile)
        {
            string rootPath = Path.Combine(Path.GetTempPath(), "pses-symlink-" + Guid.NewGuid().ToString("N"));
            string outsidePath = Path.Combine(rootPath, "outside");
            workspacePath = Path.Combine(rootPath, "workspace");
            Directory.CreateDirectory(workspacePath);
            Directory.CreateDirectory(outsidePath);

            insideFile = Path.Combine(workspacePath, "inside.ps1");
            File.WriteAllText(insideFile, "function Get-PsesSymlinkProbeInside { }");
            File.WriteAllText(Path.Combine(outsidePath, "outside.ps1"), "function Get-PsesSymlinkProbeExternal { }");

            Directory.CreateSymbolicLink(Path.Combine(workspacePath, "escape"), outsidePath);
            Directory.CreateSymbolicLink(Path.Combine(workspacePath, "loop"), ".");
            return rootPath;
        }

        private static void DeleteSymlinkFixture(string rootPath, params string[] symlinkPaths)
        {
            // Remove the links themselves first so recursive deletion can
            // never traverse them.
            foreach (string symlinkPath in symlinkPaths)
            {
                try { File.Delete(symlinkPath); } catch (Exception e) { _ = e; }
            }
            try { Directory.Delete(rootPath, recursive: true); } catch (Exception e) { _ = e; }
        }

        private static WorkspaceService SymlinkFixtureWorkspace(string workspacePath)
        {
            return new WorkspaceService(NullLoggerFactory.Instance)
            {
                WorkspaceFolders =
                {
                    new WorkspaceFolder { Uri = DocumentUri.FromFileSystemPath(workspacePath) }
                }
            };
        }

        [SkippableFact]
        public void EnumeratePSFilesSkipsSymlinkLoopAndOutsideWorkspaceWhenFollowingSymlinks()
        {
            Skip.If(VersionUtils.IsWindows, "Creating directory symlinks requires elevation on Windows.");
            string rootPath = CreateSymlinkLoopFixture(out string workspacePath, out string insideFile);
            try
            {
                WorkspaceService workspace = SymlinkFixtureWorkspace(workspacePath);
                List<string> actual = ExecuteEnumeratePSFiles(
                    workspace: workspace,
                    excludeGlobs: s_defaultExcludeGlobs,
                    includeGlobs: s_defaultIncludeGlobs,
                    maxDepth: s_defaultMaxDepth,
                    ignoreReparsePoints: false);

                // Exactly the one real file inside the workspace: no loop
                // duplicates and no script from the directory outside it.
                Assert.Equal(new[] { insideFile }, actual);
            }
            finally
            {
                DeleteSymlinkFixture(rootPath,
                    Path.Combine(workspacePath, "escape"),
                    Path.Combine(workspacePath, "loop"));
            }
        }

        [SkippableFact]
        public void EnumeratePSFilesByDefaultSkipsSymlinkLoopAndOutsideWorkspace()
        {
            Skip.If(VersionUtils.IsWindows, "Creating directory symlinks requires elevation on Windows.");
            string rootPath = CreateSymlinkLoopFixture(out string workspacePath, out string insideFile);
            try
            {
                WorkspaceService workspace = SymlinkFixtureWorkspace(workspacePath);

                // Symlinks are not followed unless the setting is enabled.
                Assert.False(workspace.FollowSymlinks);

                List<string> actual = new(workspace.EnumeratePSFiles());
                Assert.Equal(new[] { insideFile }, actual);
            }
            finally
            {
                DeleteSymlinkFixture(rootPath,
                    Path.Combine(workspacePath, "escape"),
                    Path.Combine(workspacePath, "loop"));
            }
        }

        [SkippableFact]
        public void EnumeratePSFilesIndexesInternalSymlinkedDirectoryOnlyOnce()
        {
            Skip.If(VersionUtils.IsWindows, "Creating directory symlinks requires elevation on Windows.");
            string rootPath = Path.Combine(Path.GetTempPath(), "pses-symlink-" + Guid.NewGuid().ToString("N"));
            string workspacePath = Path.Combine(rootPath, "workspace");
            string realPath = Path.Combine(workspacePath, "real");
            string linkPath = Path.Combine(workspacePath, "link");
            Directory.CreateDirectory(realPath);
            File.WriteAllText(Path.Combine(realPath, "linked.ps1"), "function Get-PsesSymlinkProbeLinked { }");
            Directory.CreateSymbolicLink(linkPath, realPath);
            try
            {
                WorkspaceService workspace = SymlinkFixtureWorkspace(workspacePath);
                List<string> actual = ExecuteEnumeratePSFiles(
                    workspace: workspace,
                    excludeGlobs: s_defaultExcludeGlobs,
                    includeGlobs: s_defaultIncludeGlobs,
                    maxDepth: s_defaultMaxDepth,
                    ignoreReparsePoints: false);

                // The file is reachable through both 'real' and 'link', but
                // must only be indexed once.
                string file = Assert.Single(actual);
                Assert.True(file.EndsWith("linked.ps1", StringComparison.Ordinal), file);
            }
            finally
            {
                DeleteSymlinkFixture(rootPath, linkPath);
            }
        }
#endif

        [Fact]
        public void CanOpenAndCloseFile()
        {
            WorkspaceService workspace = FixturesWorkspace();
            string filePath = Path.GetFullPath(Path.Combine(s_workspacePath, "rootfile.ps1"));

            ScriptFile file = workspace.GetFile(filePath);
            Assert.Equal(workspace.GetOpenedFiles(), new[] { file });

            workspace.CloseFile(file);
            Assert.Equal(workspace.GetOpenedFiles(), Array.Empty<ScriptFile>());
        }
    }
}
