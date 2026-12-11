using Newtonsoft.Json;
using System.Threading.Tasks;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using Chalmers.ILL.Members;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Chalmers.ILL.Tests.Members
{
    [TestClass]
    public class MemberFileStoreTest
    {
        string _path;

        [TestInitialize]
        public void Setup()
        {
            _path = Path.Combine(Path.GetTempPath(), "members-" + System.Guid.NewGuid().ToString("N") + ".json");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (File.Exists(_path)) File.Delete(_path);
        }

        [TestMethod]
        public void Load_MissingFile_ReturnsEmptyList()
        {
            var accounts = MemberFileStore.Load(_path);

            Assert.AreEqual(0, accounts.Count);
        }

        [TestMethod]
        public void Load_MalformedFile_ReturnsEmptyList()
        {
            File.WriteAllText(_path, "not json");

            var accounts = MemberFileStore.Load(_path);

            Assert.AreEqual(0, accounts.Count);
        }

        [TestMethod]
        public void SaveThenLoad_RoundTripsAccountData()
        {
            var accounts = new List<MemberAccount>
            {
                new MemberAccount { Login = "alice", PasswordHash = "hash", Roles = new List<string> { "Desk", "Administrator" } }
            };

            MemberFileStore.Save(accounts, _path);
            var loaded = MemberFileStore.Load(_path);

            Assert.AreEqual(1, loaded.Count);
            Assert.AreEqual("alice", loaded[0].Login);
            Assert.AreEqual("hash", loaded[0].PasswordHash);
            CollectionAssert.AreEqual(new[] { "Desk", "Administrator" }, loaded[0].Roles);
        }

        [TestMethod]
        public void Save_CalledTwice_OverwritesExistingFileContent()
        {
            MemberFileStore.Save(new List<MemberAccount> { new MemberAccount { Login = "alice" } }, _path);
            MemberFileStore.Save(new List<MemberAccount> { new MemberAccount { Login = "bob" } }, _path);

            var loaded = MemberFileStore.Load(_path);

            Assert.AreEqual(1, loaded.Count);
            Assert.AreEqual("bob", loaded[0].Login);
        }

        [TestMethod]
        public void Save_DoesNotLeaveTempFilesBehindInTargetDirectory()
        {
            MemberFileStore.Save(new List<MemberAccount> { new MemberAccount { Login = "alice" } }, _path);
            MemberFileStore.Save(new List<MemberAccount> { new MemberAccount { Login = "bob" } }, _path);

            var directory = Path.GetDirectoryName(_path);
            var leftoverTempFiles = Directory.GetFiles(directory, Path.GetFileName(_path) + ".*.tmp");

            Assert.AreEqual(0, leftoverTempFiles.Length);
        }

        [TestMethod]
        public void Update_UnreadableFile_ThrowsAndLeavesTheFileAlone()
        {
            File.WriteAllText(_path, "not json");

            Assert.ThrowsException<JsonReaderException>(() =>
                MemberFileStore.Update(_path, accounts => accounts.Add(new MemberAccount { Login = "new" })));

            Assert.AreEqual("not json", File.ReadAllText(_path));
        }

        [TestMethod]
        public void Update_EmptyFile_ThrowsAndLeavesTheFileAlone()
        {
            File.WriteAllText(_path, "");

            Assert.ThrowsException<InvalidDataException>(() =>
                MemberFileStore.Update(_path, accounts => accounts.Add(new MemberAccount { Login = "new" })));

            Assert.AreEqual("", File.ReadAllText(_path));
        }

        [TestMethod]
        public void Update_MissingFile_StartsFromNoAccounts()
        {
            MemberFileStore.Update(_path, accounts => accounts.Add(new MemberAccount { Login = "first" }));

            Assert.AreEqual("first", MemberFileStore.Load(_path).Single().Login);
        }

        [TestMethod]
        public void Update_ManyAtOnce_NoChangeIsLost()
        {
            MemberFileStore.Save(new List<MemberAccount>(), _path);

            Parallel.For(0, 40, i =>
                MemberFileStore.Update(_path, accounts => accounts.Add(new MemberAccount { Login = "user" + i })));

            Assert.AreEqual(40, MemberFileStore.Load(_path).Count);
        }
    }
}
