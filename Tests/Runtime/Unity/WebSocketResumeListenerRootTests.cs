using System.Reflection;
using NUnit.Framework;
using TurboHTTP.Unity.WebSocket;
using UnityEngine;
using UnityEngine.Scripting;

namespace TurboHTTP.Tests.UnityModule
{
    /// <summary>
    /// The WebSocket resume listener lives in an assembly that an app using only TurboHTTP.WebSocket never
    /// references, so UnityLinker keeps it only through its own roots: <c>[assembly: AlwaysLinkAssembly]</c>
    /// and <see cref="PreserveAttribute"/> on the type, its startup hook and its player messages. Without
    /// them a stripped player drops the assembly and the keep-alive never gets the resume signal (#1280).
    /// </summary>
    [TestFixture]
    public class WebSocketResumeListenerRootTests
    {
        private const BindingFlags StaticMembers = BindingFlags.Static | BindingFlags.NonPublic;
        private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.NonPublic;

        [Test]
        public void Install_IsAnAfterSceneLoadHook_AndSurvivesStripping()
        {
            var install = typeof(WebSocketResumeListener).GetMethod(nameof(WebSocketResumeListener.Install),
                StaticMembers);
            // AfterSceneLoad: the first scene is loaded, so DontDestroyOnLoad has a scene to leave.
            StrippingRoots.AssertStartupHook(install, RuntimeInitializeLoadType.AfterSceneLoad);
            PlayerStartupState.AssertDoneAtStartup(
                PlayerStartupState.WebSocketResumeListenerInstalled, "WebSocketResumeListener installed");
        }

        [Test]
        public void ListenerTypeAndPlayerMessages_ArePreserved()
        {
            StrippingRoots.AssertPreserved(typeof(WebSocketResumeListener));

            var pause = typeof(WebSocketResumeListener).GetMethod(
                nameof(WebSocketResumeListener.OnApplicationPause), InstanceMembers);
            Assert.That(pause, Is.Not.Null, "WebSocketResumeListener.OnApplicationPause(bool)");
            StrippingRoots.AssertPreserved(pause);

            var destroy = typeof(WebSocketResumeListener).GetMethod("OnDestroy", InstanceMembers);
            Assert.That(destroy, Is.Not.Null, "WebSocketResumeListener.OnDestroy");
            StrippingRoots.AssertPreserved(destroy);
        }

        [Test]
        public void UnityWebSocketAssembly_IsAlwaysLinked()
        {
            StrippingRoots.AssertAlwaysLinked(typeof(WebSocketResumeListener).Assembly);
            PlayerStartupState.AssertDoneAtStartup(
                PlayerStartupState.WebSocketResumeListenerInstalled, "WebSocketResumeListener installed");
        }
    }
}
