namespace UnitToko.Platform.Storage;

/// <summary>OS-specific private root: namespace validation, file opening and handle validation. Every failure is fail-closed.</summary>
internal interface IPrivateStorageRoot
{
    string Path { get; }
    /// <summary>Whole ancestry; throws <see cref="StorageUnavailableException"/>.</summary>
    void Validate();
    /// <summary>False when absent.</summary>
    bool ValidateLeaf(string path);
    /// <summary>Checks the open handle, not the name.</summary>
    void ValidateFile(FileStream file);
    /// <summary><paramref name="deadline"/> bounds any wait for a lock on a file this call just created.</summary>
    FileStream Open(string path, FileMode mode, FileAccess access, bool shareRead, int bufferBytes, CancellationToken deadline);
    bool IsCollision(IOException exception);
    void FlushDirectory();
}
