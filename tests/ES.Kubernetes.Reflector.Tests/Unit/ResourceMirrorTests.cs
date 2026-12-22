using System.Net;
using ES.FX.Additions.KubernetesClient.Models;
using ES.FX.Additions.KubernetesClient.Models.Extensions;
using ES.Kubernetes.Reflector.Mirroring.Core;
using ES.Kubernetes.Reflector.Watchers.Core.Events;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ES.Kubernetes.Reflector.Tests.Unit;

public class ResourceMirrorTests
{
    [Fact]
    public async Task DirectReflection_ChangingReflectsSource_StopsReflectingPreviousSource()
    {
        var mirror = new FakeSecretMirror();
        var sourceA = Source("cred-a", "1");
        var sourceB = Source("cred-b", "2");
        await mirror.Upsert(WatchEventType.Added, sourceA);
        await mirror.Upsert(WatchEventType.Added, sourceB);

        // The mirror initially reflects source A
        await mirror.Upsert(WatchEventType.Added, Reflection("source-ns/cred-a", "10"));
        Assert.Equal(["source-ns/cred-a"], mirror.WrittenFrom);

        // The mirror is switched to source B
        await mirror.Upsert(WatchEventType.Modified, Reflection("source-ns/cred-b", "11"));
        Assert.Equal(["source-ns/cred-a", "source-ns/cred-b"], mirror.WrittenFrom);

        // An update to source A must no longer be written to the mirror
        mirror.WrittenFrom.Clear();
        await mirror.Upsert(WatchEventType.Modified, Source("cred-a", "3"));

        Assert.Empty(mirror.WrittenFrom);
    }

    private static V1Secret Source(string name, string resourceVersion) => new()
    {
        Metadata = new V1ObjectMeta
        {
            NamespaceProperty = "source-ns",
            Name = name,
            ResourceVersion = resourceVersion,
            Annotations = new Dictionary<string, string>
            {
                [Annotations.Reflection.Allowed] = "true",
                [Annotations.Reflection.AllowedNamespaces] = "destination-ns"
            }
        }
    };

    private static V1Secret Reflection(string reflects, string resourceVersion) => new()
    {
        Metadata = new V1ObjectMeta
        {
            NamespaceProperty = "destination-ns",
            Name = "my-cred",
            ResourceVersion = resourceVersion,
            Annotations = new Dictionary<string, string>
            {
                [Annotations.Reflection.Reflects] = reflects
            }
        }
    };

    /// <summary>
    ///     In-memory mirror that records which source each reflection write (create or patch) came from.
    /// </summary>
    private sealed class FakeSecretMirror()
        : ResourceMirror<V1Secret>(NullLogger.Instance, Mock.Of<IKubernetes>())
    {
        private readonly Dictionary<NamespacedName, V1Secret> _resources = new();
        private V1Secret? _writeSource;

        public List<string> WrittenFrom { get; } = [];

        public Task Upsert(WatchEventType eventType, V1Secret resource)
        {
            _resources[resource.NamespacedName()] = resource;
            return Handle(new WatcherEvent { EventType = eventType, Item = resource }, CancellationToken.None);
        }

        protected override Task OnResourceApplyPatch(V1Patch source, NamespacedName refId)
        {
            WrittenFrom.Add(_writeSource!.NamespacedName().ToString());
            return Task.CompletedTask;
        }

        protected override Task OnResourceConfigurePatch(V1Secret source, JsonPatchDocument<V1Secret> patchDoc)
        {
            _writeSource = source;
            return Task.CompletedTask;
        }

        protected override Task OnResourceCreate(V1Secret item, string ns)
        {
            if (_resources.ContainsKey(new NamespacedName(ns, item.Name())))
                throw new HttpOperationException
                {
                    Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.Conflict),
                        string.Empty)
                };

            WrittenFrom.Add(_writeSource!.NamespacedName().ToString());
            return Task.CompletedTask;
        }

        protected override Task<V1Secret> OnResourceClone(V1Secret sourceResource)
        {
            _writeSource = sourceResource;
            return Task.FromResult(new V1Secret());
        }

        protected override Task OnResourceDelete(NamespacedName resourceId) => Task.CompletedTask;

        protected override Task<V1Secret[]> OnResourceWithNameList(string itemRefName,
            CancellationToken cancellationToken) => Task.FromResult(Array.Empty<V1Secret>());

        protected override Task<V1Secret> OnResourceGet(NamespacedName refId, CancellationToken cancellationToken) =>
            Task.FromResult(_resources[refId]);
    }
}
