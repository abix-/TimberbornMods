// A snapshot pairs a definition (who: id, name) with a state (what: workers, needs) by list position.
// If the two come from different versions of the list, the API reports one entity's id together with
// another entity's values, and a client that demolishes by that id hits the wrong building.

using System;
using System.Collections.Generic;
using Xunit;

namespace Timberbot
{
    // The game-independent part of the mod logs through this class, which itself needs Unity.
    internal static class TimberbotLog
    {
        public static void Error(string context, Exception ex) => throw new InvalidOperationException(context, ex);
    }

    public class ProjectionSnapshotTests
    {
        private sealed class Definition { public string Name; }
        private sealed class State { public string Name; }
        private sealed class Detail { }

        // A list of entities as the game keeps it, and the snapshot taken of it.
        private sealed class Colony
        {
            private readonly TimberbotReadV2.ProjectionSnapshot<Definition, State, Detail> _snapshot
                = new TimberbotReadV2.ProjectionSnapshot<Definition, State, Detail>();
            private readonly List<Definition> _entities = new List<Definition>();

            public Colony(params string[] names)
            {
                foreach (var name in names) Add(name);
            }

            public void Add(string name)
            {
                _entities.Add(new Definition { Name = name });
            }

            public void Remove(string name)
            {
                int index = _entities.FindIndex(entity => entity.Name == name);
                _entities.RemoveAt(index);
                _snapshot.OnRemoved(index);
            }

            // One complete capture in one go, returned as "definition=state" pairs.
            public string[] Publish()
            {
                return Pairs(_snapshot.PublishNow(0f, _entities.Count, i => _entities[i], Read));
            }

            public void RequestCapture()
            {
                // Asks like an HTTP reader does, without waiting for the answer.
                try { _snapshot.RequestFresh(false, 0); }
                catch (TimeoutException) { }
            }

            // One frame of a capture that only manages a single entity per frame.
            public void CaptureOneEntity()
                => _snapshot.ProcessPendingCapture(0f, _entities.Count, i => _entities[i], Read, null, null,
                    finalize => finalize(), () => true);

            public string[] Pairs() => Pairs(_snapshot.Current);

            private static string[] Pairs(TimberbotReadV2.ProjectionSnapshot<Definition, State, Detail>.Snapshot current)
            {
                var pairs = new string[current.Count];
                for (int i = 0; i < current.Count; i++)
                    pairs[i] = $"{current.Definitions[i].Name}={current.States[i].Name}";
                return pairs;
            }

            // How many entities have been read so far, to see how much work a frame did.
            public int Reads { get; private set; }

            private void Read(State state, int index)
            {
                Reads++;
                state.Name = _entities[index].Name;
            }
        }

        // The capture runs on the game thread: reading a whole big colony again in one frame makes it stutter.
        [Fact]
        public void AListChangedDuringACaptureDoesNotMakeOneFrameReadEverything()
        {
            // Given: a capture that has read two of five beavers
            var colony = new Colony("Ada", "Ben", "Cleo", "Dan", "Eve");
            colony.RequestCapture();
            colony.CaptureOneEntity();
            colony.CaptureOneEntity();

            // When: one that was read dies, one is born, and the capture goes on for a frame
            colony.Remove("Ada");
            colony.Add("Finn");
            var before = colony.Reads;
            colony.CaptureOneEntity();

            // Then: even a newborn must wait its turn within the frame budget
            Assert.Equal(1, colony.Reads - before);
        }

        // In a big colony something is built or dies all the time. A capture that starts anew each time
        // would never finish, and whoever asked would wait for ever.
        [Fact]
        public void ACaptureEndsAlthoughTheListChangesInEveryFrame()
        {
            // Given: a capture of five beavers
            var colony = new Colony("Ada", "Ben", "Cleo", "Dan", "Eve");
            colony.RequestCapture();

            // When: in every frame one dies and one is born
            var oldest = new Queue<string>(new[] { "Ada", "Ben", "Cleo", "Dan", "Eve" });
            for (int frame = 0; frame < 5 && colony.Pairs().Length == 0; frame++)
            {
                colony.CaptureOneEntity();
                if (colony.Pairs().Length > 0) break;
                colony.Remove(oldest.Dequeue());
                colony.Add("Kid" + frame);
                oldest.Enqueue("Kid" + frame);
            }

            // Then: it was published, and every entry pairs a beaver with its own values
            Assert.Equal(5, colony.Pairs().Length);
            Assert.All(colony.Pairs(), pair => Assert.Equal(pair.Split('=')[0], pair.Split('=')[1]));
        }

        // A second change must neither skip the next survivor nor read past the end.
        [Fact]
        public void ContinuousChangesKeepTheNextUnreadEntityInOrder()
        {
            var colony = new Colony("Ada", "Ben", "Cleo", "Dan");
            colony.RequestCapture();
            colony.CaptureOneEntity();
            colony.Add("Eve");
            colony.CaptureOneEntity();

            colony.Remove("Ada");
            colony.Remove("Dan");
            colony.Add("Finn");
            for (int frame = 0; frame < 3; frame++) colony.CaptureOneEntity();

            Assert.Equal(new[] { "Ada=Ada", "Ben=Ben", "Cleo=Cleo" }, colony.Pairs());
            Assert.Equal(new[] { "Ben=Ben", "Cleo=Cleo", "Eve=Eve", "Finn=Finn" }, colony.Publish());
        }

        // Placement queries must not overwrite a half-filled response for a waiting HTTP reader.
        [Fact]
        public void PlacementDuringCaptureLeavesTheCapturedRowsIntact()
        {
            var colony = new Colony("Ada", "Ben");
            colony.RequestCapture();
            colony.CaptureOneEntity();
            colony.Add("Cleo");

            colony.Remove("Ada");
            var placement = colony.Publish();
            colony.CaptureOneEntity();
            colony.CaptureOneEntity();

            Assert.Equal(new[] { "Ben=Ben", "Cleo=Cleo" }, placement);
            Assert.Equal(new[] { "Ada=Ada", "Ben=Ben" }, colony.Pairs());
        }

        // The mod alternates between two buffers, so both have to learn about a demolished building.
        [Fact]
        public void EveryCaptureAfterARemovalPairsDefinitionsAndStates()
        {
            // Given: both buffers have been used
            var colony = new Colony("Pump", "Path", "Farm");
            colony.Publish();
            colony.Publish();

            // When
            colony.Remove("Pump");
            var first = colony.Publish();
            var second = colony.Publish();

            // Then
            Assert.Equal(new[] { "Path=Path", "Farm=Farm" }, first);
            Assert.Equal(new[] { "Path=Path", "Farm=Farm" }, second);
        }

        // A large colony is captured over several frames, and beavers die and are born in between.
        [Fact]
        public void AChangedListDoesNotMakeTheReaderWaitForARestart()
        {
            // Given: a capture that has read one of three beavers
            var colony = new Colony("Ada", "Ben", "Cleo");
            colony.RequestCapture();
            colony.CaptureOneEntity();

            // When: one dies and one is born, so the count stays the same, and the capture goes on
            colony.Remove("Ada");
            colony.Add("Dan");
            for (int frame = 0; frame < 3; frame++) colony.CaptureOneEntity();

            // The current reader gets the rows sampled during its capture. The next sees the birth.
            Assert.Equal(3, colony.Reads);
            Assert.Equal(new[] { "Ada=Ada", "Ben=Ben", "Cleo=Cleo" }, colony.Pairs());
            Assert.Equal(new[] { "Ben=Ben", "Cleo=Cleo", "Dan=Dan" }, colony.Publish());
        }
    }
}
