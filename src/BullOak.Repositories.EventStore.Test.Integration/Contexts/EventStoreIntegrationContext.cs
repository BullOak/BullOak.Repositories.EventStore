using EventStore.Client;

namespace BullOak.Repositories.EventStore.Test.Integration.Contexts {
    using Config;
    using Components;
    using Session;
    using Newtonsoft.Json;
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Reflection;
    using System.Threading.Tasks;
    using Events;
    using Streams;

    internal class EventStoreIntegrationContext {
        private readonly PassThroughValidator validator;
        private static IHoldAllConfiguration configuration;

        public IStoreEventsToStream EventWriter { get; private set; }
        public IReadEventsFromStream EventReader { get; private set; }

        private EventStoreRepository<string, IHoldHigherOrder> repository;

        private EventStoreRepository<string, IHoldHigherOrder> Repository {
            get {
                if (repository == null)
                    BuildRepositories().Wait();

                return repository;
            }
        }

        public EventStoreReadOnlyRepository<string, IHoldHigherOrder> ReadOnlyRepository {
            get {
                if (readOnlyRepository == null)
                    BuildRepositories().Wait();

                return readOnlyRepository;
            }
        }

        public async Task BuildRepositories() {
            EventReader = await ConfigureReader();
            EventWriter = await ConfigureWriter();

            repository = new EventStoreRepository<string, IHoldHigherOrder>(validator, configuration, EventReader,
                EventWriter, DateTimeProvider);
            readOnlyRepository = new EventStoreReadOnlyRepository<string, IHoldHigherOrder>(configuration, EventReader);
        }

        private EventStoreClient connV20;

        private EventStoreReadOnlyRepository<string, IHoldHigherOrder> readOnlyRepository;

        public TestDateTimeProvider DateTimeProvider { get; }

        public EventStoreIntegrationContext(PassThroughValidator validator) {
            this.validator = validator;
            DateTimeProvider = new TestDateTimeProvider();
        }

        public static void SetupNode() {
            configuration = Configuration.Begin()
                .WithDefaultCollection()
                .WithDefaultStateFactory()
                .NeverUseThreadSafe()
                .WithNoEventPublisher()
                .WithAnyAppliersFrom(Assembly.GetExecutingAssembly())
                .AndNoMoreAppliers()
                .WithNoUpconverters()
                .Build();
        }

        async Task<IReadEventsFromStream> ConfigureReader()
            => new GrpcEventReader(await ConfigureEventStoreGrpc(), configuration);

        async Task<IStoreEventsToStream> ConfigureWriter()
            => new GrpcEventWriter(await ConfigureEventStoreGrpc());

        public static void TeardownNode() { }

        public async Task<IManageSessionOf<IHoldHigherOrder>> StartSession(string streamName,
            DateTime? appliesAt = null, bool optimizeForShortStreams = true) {
            var session = await Repository.BeginSessionFor(streamName, appliesAt: appliesAt,
                    optimization: optimizeForShortStreams ? OptimizeFor.ShortStreams : OptimizeFor.LongStreams)
                .ConfigureAwait(false);
            return session;
        }

        public async Task<IEnumerable<ReadModel<IHoldHigherOrder>>> ReadAllEntitiesFromCategory(string categoryName,
            DateTime? appliesAt = null) {
            return await ReadOnlyRepository.ReadAllEntitiesFromCategory(categoryName, e => {
                if (!appliesAt.HasValue || e.Metadata?.Properties == null) return true;

                return e.Metadata.TimeStamp <= appliesAt;
            }).ConfigureAwait(false);
        }

        public async Task AppendEventsToCurrentStream(string id, IMyEvent[] events) {
            using (var session = await StartSession(id)) {
                session.AddEvents(events);
                await session.SaveChanges();
            }
        }

        public Task SoftDeleteStream(string id)
            => Repository.SoftDelete(id);


        public Task HardDeleteStream(string id)
            => connV20.TombstoneAsync(id,StreamState.Any);

        public Task<StoredEvent[]> ReadEventsFromStreamRaw(string id)
            => GrpcReadEventsFromStreamRaw(id);

        private async Task<StoredEvent[]> GrpcReadEventsFromStreamRaw(string id) {
            var readResults = connV20.ReadStreamAsync(Direction.Forwards, id, StreamPosition.Start);
            return await readResults
                .Where(e => e.Event != null)
                .Select(e => e.Event.ToStoredEvent(configuration.StateFactory))
                .ToArrayAsync();
        }

        internal Task WriteEventsToStreamRaw(string currentStreamInUse, IEnumerable<MyEvent> myEvents)
            => GrpcWriteEventsToStreamRaw(currentStreamInUse, myEvents);
        private async Task GrpcWriteEventsToStreamRaw(string currentStreamInUse, IEnumerable<MyEvent> myEvents) {
            await connV20.AppendToStreamAsync(currentStreamInUse, StreamState.Any,
                myEvents.Select(e => {
                    var serialized = JsonConvert.SerializeObject(e);
                    var bytes = System.Text.Encoding.UTF8.GetBytes(serialized);
                    return new EventData(Uuid.NewUuid(), e.GetType().AssemblyQualifiedName, bytes,
                        null);
                }));
        }



        private async Task<EventStoreClient> ConfigureEventStoreGrpc() {
            if (connV20 != null)
                return connV20;

            var settings = EventStoreClientSettings
                .Create("esdb://localhost:2113?tls=false");
            var client = new EventStoreClient(settings);
            var projectionsClient = new EventStoreProjectionManagementClient(settings);

            await projectionsClient.EnableAsync("$by_category");

            await Task.Delay(TimeSpan.FromSeconds(3));
            connV20 = client;
            return client;
        }
    }
}
