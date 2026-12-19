// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.PowerShell.EditorServices.Logging;
using Microsoft.PowerShell.EditorServices.Utility;

namespace Microsoft.PowerShell.EditorServices.Services.Workspace
{
    /// <summary>
    /// A FileSystem wrapper class which only returns files and directories that the consumer is interested in,
    /// with a maximum recursion depth and silently ignores most file system errors. Typically this is used by the
    /// Microsoft.Extensions.FileSystemGlobbing library.
    /// </summary>
    internal class WorkspaceFileSystemWrapperFactory
    {
        // FileSystemInfo.LinkTarget is not part of netstandard2.0, so resolve link
        // targets through reflection when the runtime provides them (all supported
        // .NET / PowerShell 7+ hosts do). When unavailable, reparse points whose
        // target cannot be verified are not followed.
        private static readonly PropertyInfo s_linkTargetProperty = GetLinkTargetProperty();

        private readonly string[] _allowedExtensions;
        private readonly bool _ignoreReparsePoints;
        private readonly string _canonicalRootPath;
        private readonly HashSet<string> _visitedCanonicalDirectories;
        private readonly Dictionary<string, string> _linkTargetCache = new();
        private readonly object _visitedDirectoriesLock = new();
        private readonly object _linkTargetCacheLock = new();

        /// <summary>
        /// Gets the maximum depth of the directories that will be searched
        /// </summary>
        internal int MaxRecursionDepth { get; }

        /// <summary>
        /// Gets the logging facility
        /// </summary>
        internal ILogger Logger { get; }

        /// <summary>
        /// Gets the directory where the factory is rooted. Only files and directories at this level, or deeper, will be visible
        /// by the wrapper
        /// </summary>
        public DirectoryInfoBase RootDirectory { get; }

        /// <summary>
        /// Creates a new FileWrapper Factory
        /// </summary>
        /// <param name="rootPath">The path to the root directory for the factory.</param>
        /// <param name="recursionDepthLimit">The maximum directory depth.</param>
        /// <param name="allowedExtensions">An array of file extensions that will be visible from the factory. For example [".ps1", ".psm1"]</param>
        /// <param name="ignoreReparsePoints">Whether objects which are Reparse Points should be ignored. https://docs.microsoft.com/en-us/windows/desktop/fileio/reparse-points</param>
        /// <param name="logger">An ILogger implementation used for writing log messages.</param>
        public WorkspaceFileSystemWrapperFactory(string rootPath, int recursionDepthLimit, string[] allowedExtensions, bool ignoreReparsePoints, ILogger logger)
        {
            MaxRecursionDepth = recursionDepthLimit;
            _canonicalRootPath = GetCanonicalPath(rootPath);
            _visitedCanonicalDirectories = new HashSet<string>(StringComparer.Ordinal)
            {
                NormalizeCanonicalPath(_canonicalRootPath)
            };
            RootDirectory = new WorkspaceFileSystemDirectoryWrapper(this, new DirectoryInfo(rootPath), 0);
            _allowedExtensions = allowedExtensions;
            _ignoreReparsePoints = ignoreReparsePoints;
            Logger = logger;
        }

        /// <summary>
        /// Creates a wrapped <see cref="DirectoryInfoBase" /> object from <see cref="DirectoryInfo" />.
        /// </summary>
        internal DirectoryInfoBase CreateDirectoryInfoWrapper(DirectoryInfo dirInfo, int depth) =>
            new WorkspaceFileSystemDirectoryWrapper(this, dirInfo, depth >= 0 ? depth : 0);

        /// <summary>
        /// Creates a wrapped <see cref="FileInfoBase" /> object from <see cref="FileInfo" />.
        /// </summary>
        internal FileInfoBase CreateFileInfoWrapper(FileInfo fileInfo, int depth) =>
            new WorkspaceFileSystemFileInfoWrapper(this, fileInfo, depth >= 0 ? depth : 0);

        /// <summary>
        /// Enumerates all objects in the specified directory and ignores most errors
        /// </summary>
        internal IEnumerable<FileSystemInfo> SafeEnumerateFileSystemInfos(DirectoryInfo dirInfo)
        {
            // Find the subdirectories
            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(dirInfo.FullName, "*", SearchOption.TopDirectoryOnly);
            }
            catch (DirectoryNotFoundException e)
            {
                Logger.LogHandledException(
                    $"Could not enumerate directories in the path '{dirInfo.FullName}' due to it being an invalid path",
                    e);

                yield break;
            }
            catch (PathTooLongException e)
            {
                Logger.LogHandledException(
                    $"Could not enumerate directories in the path '{dirInfo.FullName}' due to the path being too long",
                    e);

                yield break;
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
            {
                Logger.LogHandledException(
                    $"Could not enumerate directories in the path '{dirInfo.FullName}' due to the path not being accessible",
                    e);

                yield break;
            }
            catch (Exception e)
            {
                Logger.LogHandledException(
                    $"Could not enumerate directories in the path '{dirInfo.FullName}' due to an exception",
                    e);

                yield break;
            }
            foreach (string dirPath in subDirs)
            {
                DirectoryInfo subDirInfo = new(dirPath);
                if (_ignoreReparsePoints && (subDirInfo.Attributes & FileAttributes.ReparsePoint) != 0) { continue; }
                // Even when symlinks are being followed, never descend into a directory
                // that has already been visited (e.g. a link back to an ancestor) or
                // whose resolved target lies outside the workspace root (e.g. a link
                // to '/', '..', or a sibling directory outside the workspace).
                if (!TryVisitDirectory(subDirInfo)) { continue; }
                yield return subDirInfo;
            }

            // Find the files
            string[] filePaths;
            try
            {
                filePaths = Directory.GetFiles(dirInfo.FullName, "*", SearchOption.TopDirectoryOnly);
            }
            catch (DirectoryNotFoundException e)
            {
                Logger.LogHandledException(
                    $"Could not enumerate files in the path '{dirInfo.FullName}' due to it being an invalid path",
                    e);

                yield break;
            }
            catch (PathTooLongException e)
            {
                Logger.LogHandledException(
                    $"Could not enumerate files in the path '{dirInfo.FullName}' due to the path being too long",
                    e);

                yield break;
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
            {
                Logger.LogHandledException(
                    $"Could not enumerate files in the path '{dirInfo.FullName}' due to the path not being accessible",
                    e);

                yield break;
            }
            catch (Exception e)
            {
                Logger.LogHandledException(
                    $"Could not enumerate files in the path '{dirInfo.FullName}' due to an exception",
                    e);

                yield break;
            }
            foreach (string filePath in filePaths)
            {
                FileInfo fileInfo = new(filePath);
                bool isReparsePoint = (fileInfo.Attributes & FileAttributes.ReparsePoint) != 0;
                if (_ignoreReparsePoints && isReparsePoint) { continue; }
                // A symlinked file is only indexed when following symlinks, and only
                // when its resolved target stays inside the workspace root. Files in
                // a directory that was entered normally need no extra check: the
                // directory itself was already verified when it was entered.
                if (isReparsePoint && !IsFileInsideWorkspaceRoot(fileInfo)) { continue; }
                if (_allowedExtensions == null || _allowedExtensions.Length == 0) { yield return fileInfo; continue; }
                foreach (string extension in _allowedExtensions)
                {
                    if (fileInfo.Extension == extension) { yield return fileInfo; break; }
                }
            }
        }

        /// <summary>
        /// Determines whether enumeration should descend into a subdirectory found
        /// while enumerating its parent. Returns false (and the directory is
        /// skipped) when the directory's resolved target is outside the workspace
        /// root, when it cannot be verified, or when the same directory has
        /// already been visited through another path (a symlink loop or alias).
        /// </summary>
        internal bool TryVisitDirectory(DirectoryInfo dirInfo)
        {
            string canonicalPath = GetCanonicalPathInsideRoot(dirInfo);
            if (canonicalPath == null) { return false; }

            lock (_visitedDirectoriesLock)
            {
                return _visitedCanonicalDirectories.Add(NormalizeCanonicalPath(canonicalPath));
            }
        }

        /// <summary>
        /// Determines whether the globbing matcher may enter a named subdirectory.
        /// The directory is marked visited so a later enumeration reaching the
        /// same directory through a different path does not index it twice.
        /// </summary>
        internal bool IsInsideWorkspaceRoot(DirectoryInfo dirInfo)
        {
            string canonicalPath = GetCanonicalPathInsideRoot(dirInfo);
            if (canonicalPath == null) { return false; }

            lock (_visitedDirectoriesLock)
            {
                _visitedCanonicalDirectories.Add(NormalizeCanonicalPath(canonicalPath));
            }
            return true;
        }

        internal bool IsFileInsideWorkspaceRoot(FileInfo fileInfo)
        {
            try
            {
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0 && s_linkTargetProperty == null)
                {
                    // The target of this link cannot be verified on this runtime.
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }

            return IsPathInsideRoot(GetCanonicalPath(fileInfo.FullName));
        }

        private string GetCanonicalPathInsideRoot(DirectoryInfo dirInfo)
        {
            try
            {
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0 && s_linkTargetProperty == null)
                {
                    // The target of this link cannot be verified on this runtime.
                    return null;
                }
            }
            catch (Exception)
            {
                return null;
            }

            string canonicalPath = GetCanonicalPath(dirInfo.FullName);
            return IsPathInsideRoot(canonicalPath) ? canonicalPath : null;
        }

        private bool IsPathInsideRoot(string canonicalPath)
        {
            string normalizedRoot = NormalizeCanonicalPath(_canonicalRootPath);
            string normalizedCandidate = NormalizeCanonicalPath(canonicalPath);

            if (string.Equals(normalizedCandidate, normalizedRoot, StringComparison.Ordinal)) { return true; }

            string rootPrefix = normalizedRoot.Length > 0 && normalizedRoot[normalizedRoot.Length - 1] == Path.DirectorySeparatorChar
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(rootPrefix, StringComparison.Ordinal);
        }

        private static string NormalizeCanonicalPath(string canonicalPath)
            => VersionUtils.IsLinux ? canonicalPath : canonicalPath.ToUpperInvariant();

        /// <summary>
        /// Resolves a path to the directory it finally points at by substituting
        /// the target of every symlink component in the path. Only the final
        /// component is resolved by the runtime APIs, so each component is
        /// checked in turn and resolution restarts after a substitution. The
        /// number of substitutions is bounded so mutual link cycles terminate.
        /// </summary>
        private string GetCanonicalPath(string path)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }

            if (s_linkTargetProperty == null) { return TrimTrailingDirectorySeparators(fullPath); }

            for (int attempt = 0; attempt < 40; attempt++)
            {
                string pathRoot = Path.GetPathRoot(fullPath) ?? string.Empty;
                string[] components = fullPath
                    .Substring(pathRoot.Length)
                    .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);

                string currentPath = pathRoot;
                bool restarted = false;
                for (int i = 0; i < components.Length; i++)
                {
                    currentPath = Path.Combine(currentPath, components[i]);
                    string linkTarget = GetLinkTarget(currentPath);
                    if (linkTarget == null) { continue; }

                    if (!Path.IsPathRooted(linkTarget))
                    {
                        linkTarget = Path.Combine(Path.GetDirectoryName(currentPath) ?? pathRoot, linkTarget);
                    }
                    for (int j = i + 1; j < components.Length; j++)
                    {
                        linkTarget = Path.Combine(linkTarget, components[j]);
                    }

                    try
                    {
                        fullPath = Path.GetFullPath(linkTarget);
                    }
                    catch (Exception)
                    {
                        return TrimTrailingDirectorySeparators(linkTarget);
                    }
                    restarted = true;
                    break;
                }

                if (!restarted) { break; }
            }

            return TrimTrailingDirectorySeparators(fullPath);
        }

        private string GetLinkTarget(string path)
        {
            string cacheKey = NormalizeCanonicalPath(path);
            lock (_linkTargetCacheLock)
            {
                if (_linkTargetCache.TryGetValue(cacheKey, out string cachedTarget))
                {
                    return cachedTarget.Length == 0 ? null : cachedTarget;
                }
            }

            string linkTarget;
            try
            {
                linkTarget = s_linkTargetProperty.GetValue(new DirectoryInfo(path)) as string;
            }
            catch (Exception)
            {
                // Not a link (or its target cannot be read); treat as a plain path.
                linkTarget = null;
            }

            lock (_linkTargetCacheLock)
            {
                _linkTargetCache[cacheKey] = linkTarget ?? string.Empty;
            }
            return linkTarget;
        }

        private static PropertyInfo GetLinkTargetProperty()
        {
            try
            {
                return typeof(DirectoryInfo).GetProperty("LinkTarget", BindingFlags.Public | BindingFlags.Instance);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string TrimTrailingDirectorySeparators(string path)
        {
            string pathRoot = Path.GetPathRoot(path) ?? string.Empty;
            while (path.Length > pathRoot.Length &&
                   (path[path.Length - 1] == Path.DirectorySeparatorChar ||
                    path[path.Length - 1] == Path.AltDirectorySeparatorChar))
            {
                path = path.Substring(0, path.Length - 1);
            }
            return path;
        }
    }

    /// <summary>
    /// Wraps an instance of <see cref="DirectoryInfo" /> and provides implementation of
    /// <see cref="DirectoryInfoBase" />.
    /// Based on https://github.com/aspnet/Extensions/blob/c087cadf1dfdbd2b8785ef764e5ef58a1a7e5ed0/src/FileSystemGlobbing/src/Abstractions/DirectoryInfoWrapper.cs
    /// </summary>
    internal class WorkspaceFileSystemDirectoryWrapper : DirectoryInfoBase
    {
        private readonly DirectoryInfo _concreteDirectoryInfo;
        private readonly bool _isParentPath;
        private readonly WorkspaceFileSystemWrapperFactory _fsWrapperFactory;
        private readonly int _depth;

        /// <summary>
        /// Initializes an instance of <see cref="WorkspaceFileSystemDirectoryWrapper" />.
        /// </summary>
        public WorkspaceFileSystemDirectoryWrapper(WorkspaceFileSystemWrapperFactory factory, DirectoryInfo directoryInfo, int depth)
        {
            _concreteDirectoryInfo = directoryInfo;
            _isParentPath = depth == 0;
            _fsWrapperFactory = factory;
            _depth = depth;
        }

        /// <inheritdoc />
        public override IEnumerable<FileSystemInfoBase> EnumerateFileSystemInfos()
        {
            if (!_concreteDirectoryInfo.Exists || _depth >= _fsWrapperFactory.MaxRecursionDepth) { yield break; }
            foreach (FileSystemInfo fileSystemInfo in _fsWrapperFactory.SafeEnumerateFileSystemInfos(_concreteDirectoryInfo))
            {
                switch (fileSystemInfo)
                {
                    case DirectoryInfo dirInfo:
                        yield return _fsWrapperFactory.CreateDirectoryInfoWrapper(dirInfo, _depth + 1);
                        break;
                    case FileInfo fileInfo:
                        yield return _fsWrapperFactory.CreateFileInfoWrapper(fileInfo, _depth);
                        break;
                    default:
                        // We should NEVER get here, but if we do just continue on
                        break;
                }
            }
        }

        /// <summary>
        /// Returns an instance of <see cref="DirectoryInfoBase" /> that represents a subdirectory.
        /// </summary>
        /// <remarks>
        /// If <paramref name="name" /> equals '..', this returns the parent directory.
        /// </remarks>
        /// <param name="name">The directory name.</param>
        /// <returns>The directory</returns>
        public override DirectoryInfoBase GetDirectory(string name)
        {
            bool isParentPath = string.Equals(name, "..", StringComparison.Ordinal);

            if (isParentPath) { return ParentDirectory; }

            DirectoryInfo[] dirs = _concreteDirectoryInfo.GetDirectories(name);

            if (dirs.Length == 1)
            {
                // The matcher reaches named segments through here rather than
                // through enumeration, so apply the same containment check:
                // never enter a directory whose resolved target is outside the
                // workspace root (e.g. a symlink escaping the workspace).
                if (!_fsWrapperFactory.IsInsideWorkspaceRoot(dirs[0])) { return null; }
                return _fsWrapperFactory.CreateDirectoryInfoWrapper(dirs[0], _depth + 1);
            }
            if (dirs.Length == 0) { return null; }
            // This shouldn't happen. The parameter name isn't supposed to contain wild card.
            throw new InvalidOperationException(
                string.Format(
                    System.Globalization.CultureInfo.CurrentCulture,
                    "More than one sub directories are found under {0} with name {1}.",
                    _concreteDirectoryInfo.FullName, name));
        }

        /// <inheritdoc />
        public override FileInfoBase GetFile(string name) => _fsWrapperFactory.CreateFileInfoWrapper(new FileInfo(Path.Combine(_concreteDirectoryInfo.FullName, name)), _depth);

        /// <inheritdoc />
        public override string Name => _isParentPath ? ".." : _concreteDirectoryInfo.Name;

        /// <summary>
        /// Returns the full path to the directory.
        /// </summary>
        public override string FullName => _concreteDirectoryInfo.FullName;

        /// <summary>
        /// Safely calculates the parent of this directory, swallowing most errors.
        /// </summary>
        private DirectoryInfoBase SafeParentDirectory()
        {
            try
            {
                return _fsWrapperFactory.CreateDirectoryInfoWrapper(_concreteDirectoryInfo.Parent, _depth - 1);
            }
            catch (DirectoryNotFoundException e)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteDirectoryInfo.FullName}' due to it being an invalid path",
                    e);
            }
            catch (PathTooLongException e)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteDirectoryInfo.FullName}' due to the path being too long",
                    e);
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteDirectoryInfo.FullName}' due to the path not being accessible",
                    e);
            }
            catch (Exception e)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteDirectoryInfo.FullName}' due to an exception",
                    e);
            }
            return null;
        }

        /// <summary>
        /// Returns the parent directory. (Overrides <see cref="FileSystemInfoBase.ParentDirectory" />).
        /// </summary>
        public override DirectoryInfoBase ParentDirectory => SafeParentDirectory();
    }

    /// <summary>
    /// Wraps an instance of <see cref="FileInfo" /> to provide implementation of <see cref="FileInfoBase" />.
    /// </summary>
    internal class WorkspaceFileSystemFileInfoWrapper : FileInfoBase
    {
        private readonly FileInfo _concreteFileInfo;
        private readonly WorkspaceFileSystemWrapperFactory _fsWrapperFactory;
        private readonly int _depth;

        /// <summary>
        /// Initializes instance of <see cref="FileInfoWrapper" /> to wrap the specified object <see cref="FileInfo" />.
        /// </summary>
        public WorkspaceFileSystemFileInfoWrapper(WorkspaceFileSystemWrapperFactory factory, FileInfo fileInfo, int depth)
        {
            _fsWrapperFactory = factory;
            _concreteFileInfo = fileInfo;
            _depth = depth;
        }

        /// <summary>
        /// The file name. (Overrides <see cref="FileSystemInfoBase.Name" />).
        /// </summary>
        public override string Name => _concreteFileInfo.Name;

        /// <summary>
        /// The full path of the file. (Overrides <see cref="FileSystemInfoBase.FullName" />).
        /// </summary>
        public override string FullName => _concreteFileInfo.FullName;

        /// <summary>
        /// Safely calculates the parent of this file, swallowing most errors.
        /// </summary>
        private DirectoryInfoBase SafeParentDirectory()
        {
            try
            {
                return _fsWrapperFactory.CreateDirectoryInfoWrapper(_concreteFileInfo.Directory, _depth);
            }
            catch (DirectoryNotFoundException e)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteFileInfo.FullName}' due to it being an invalid path",
                    e);
            }
            catch (PathTooLongException e)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteFileInfo.FullName}' due to the path being too long",
                    e);
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteFileInfo.FullName}' due to the path not being accessible",
                    e);
            }
            catch (Exception e)
            {
                _fsWrapperFactory.Logger.LogHandledException(
                    $"Could not get parent of '{_concreteFileInfo.FullName}' due to an exception",
                    e);
            }
            return null;
        }

        /// <summary>
        /// The directory containing the file. (Overrides <see cref="FileSystemInfoBase.ParentDirectory" />).
        /// </summary>
        public override DirectoryInfoBase ParentDirectory => SafeParentDirectory();
    }
}
