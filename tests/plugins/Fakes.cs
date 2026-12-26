using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace Pdw.FeatureFlags.Tests
{
    internal sealed class FakeService : IOrganizationService
    {
        public Func<QueryExpression, EntityCollection> OnQuery;
        public Func<OrganizationRequest, OrganizationResponse> OnExecute;
        public int Executions;

        public EntityCollection RetrieveMultiple(QueryBase query) => OnQuery((QueryExpression)query);
        public OrganizationResponse Execute(OrganizationRequest request) { Executions++; return OnExecute(request); }
        public Guid Create(Entity entity) => throw new NotSupportedException();
        public Entity Retrieve(string n, Guid id, ColumnSet c) => throw new NotSupportedException();
        public void Update(Entity entity) => throw new NotSupportedException();
        public void Delete(string n, Guid id) => throw new NotSupportedException();
        public void Associate(string n, Guid id, Relationship r, EntityReferenceCollection e) => throw new NotSupportedException();
        public void Disassociate(string n, Guid id, Relationship r, EntityReferenceCollection e) => throw new NotSupportedException();
    }

    internal sealed class FakeContext : IPluginExecutionContext
    {
        public ParameterCollection InputParameters { get; } = new ParameterCollection();
        public ParameterCollection OutputParameters { get; } = new ParameterCollection();
        public ParameterCollection SharedVariables { get; } = new ParameterCollection();
        public EntityImageCollection PreEntityImages { get; } = new EntityImageCollection();
        public EntityImageCollection PostEntityImages { get; } = new EntityImageCollection();
        public Guid OrganizationId { get; set; } = Guid.NewGuid();
        public Guid UserId { get; set; } = Guid.NewGuid();
        public int Stage => 30;
        public IPluginExecutionContext ParentContext { get; set; }
        public int Mode => 0;
        public int IsolationMode => 2;
        public int Depth => 1;
        public string MessageName { get; set; } = "";
        public string PrimaryEntityName => "";
        public Guid? RequestId => null;
        public string SecondaryEntityName => "";
        public Guid InitiatingUserId => UserId;
        public Guid BusinessUnitId => Guid.Empty;
        public string OrganizationName => "";
        public Guid PrimaryEntityId => Guid.Empty;
        public EntityReference OwningExtension => null;
        public Guid CorrelationId => Guid.Empty;
        public bool IsExecutingOffline => false;
        public bool IsOfflinePlayback => false;
        public bool IsInTransaction => true;
        public Guid OperationId => Guid.Empty;
        public DateTime OperationCreatedOn => DateTime.UtcNow;
    }

    internal sealed class FakeProvider : IServiceProvider, IOrganizationServiceFactory, ITracingService
    {
        public readonly FakeService Service = new FakeService();
        public IOrganizationService Store;
        public readonly FakeContext Context = new FakeContext();
        public readonly List<string> Traces = new List<string>();
        public readonly List<Guid?> ServiceUsers = new List<Guid?>();

        public object GetService(Type type) => type == typeof(IPluginExecutionContext) ? Context : (object)this;
        public IOrganizationService CreateOrganizationService(Guid? userId) { ServiceUsers.Add(userId); return Store ?? Service; }
        public void Trace(string format, params object[] args) => Traces.Add(string.Format(format, args));
    }
}
