using SingBoxManager.Domain;

namespace SingBoxManager.Application;

public interface IStore
{
    Snapshot? Load();
    void Save(Snapshot state, string operation);
    void Audit(string operation, string result);
    IEnumerable<string> History();
}

public interface IRuntime
{
    bool Pending { get; }
    bool ExportsOnly { get; }
    void MarkExportsPending();
    bool Matches(Snapshot live);
    void Validate(Snapshot live);
    void Stage(Snapshot live, bool force);
    void Activate();
    void Restore(Snapshot? previous);
    void Complete();
    void Probe(string domain);
    void Maintain() { }
}

public interface IExports
{
    void Sync(Snapshot live);
    string Write(string domain, User user);
}

public interface IBackup
{
    string Create(Snapshot state, string passphrase);
    Snapshot Read(string path, string passphrase);
}
