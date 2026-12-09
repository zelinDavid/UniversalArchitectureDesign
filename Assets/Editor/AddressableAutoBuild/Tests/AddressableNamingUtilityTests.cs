using NUnit.Framework;

namespace UniversalArchitectureDesign.Editor.AddressableAutoBuild.Tests
{
    public sealed class AddressableNamingUtilityTests
    {
        [Test]
        public void BuildGroupName_UsesTypeAndResourceFolder()
        {
            Assert.AreEqual(
                "Model_Knight",
                AddressableNamingUtility.BuildGroupName(AddressableResourceType.Model, "Knight"));
            Assert.AreEqual(
                "UI_LoginPanel",
                AddressableNamingUtility.BuildGroupName(AddressableResourceType.UI, "LoginPanel"));
        }

        [Test]
        public void BuildGroupName_PreservesHotUpdateRelativeFolders()
        {
            Assert.AreEqual(
                "HotUpdateDll_Game_Battle",
                AddressableNamingUtility.BuildGroupName(AddressableResourceType.HotUpdateDll, "Game/Battle"));
            Assert.AreEqual(
                "HotUpdateDll_Framework_UI",
                AddressableNamingUtility.BuildGroupName(AddressableResourceType.HotUpdateDll, "Framework/UI"));
        }

        [Test]
        public void BuildPublicAddress_MultipleHotUpdateDllsIncludeAssemblyName()
        {
            Assert.AreEqual(
                "HotUpdateDll_Game_Battle_Game_Battle_Logic",
                AddressableBuildPlanner.BuildPublicAddress(
                    AddressableResourceType.HotUpdateDll,
                    "HotUpdateDll_Game_Battle",
                    "Assets/Generated/HotUpdateDll/Game/Battle/Game.Battle.Logic.dll.bytes",
                    string.Empty,
                    2));
        }

        [Test]
        public void NormalizeSegment_RemovesBundleUnsafeCharacters()
        {
            Assert.AreEqual("Game_HotUpdate", AddressableNamingUtility.NormalizeSegment("Game.HotUpdate"));
            Assert.AreEqual("UI_LoginPanel", AddressableNamingUtility.NormalizeSegment("UI / LoginPanel"));
        }
    }
}
