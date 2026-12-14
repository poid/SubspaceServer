using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using QS.Bots.Ai.Learned;          // PolicyNetwork, ModelRules
using QS.Bots.Brains;              // LearnedBallBrain
using QS.Physics.Legacy;           // ReplayController
using SS.Core;
using SS.Core.ComponentInterfaces; // ILogManager
using SS.Packets.Game;             // ShipType

namespace SS.Bots
{
    /// <summary>
    /// The trained networks the zone has for <c>learned</c> bots: the <c>.qsbot</c> files in <c>conf/bots</c>, by file name. They
    /// are made by the QS repository's <c>Bots/QS.Bots.Learning</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="Refresh"/> reads the folder: call it on the mainloop, where the server reads its other configuration, when
    /// the module loads and when an arena starts. A network is read-only, so any number of bots on any threads share one; a
    /// bot keeps the one it was made with when its file changes.
    /// </remarks>
    internal sealed class LearnedModels(ILogManager logManager)
    {
        private const string Folder = "conf/bots";
        private const string Extension = ".qsbot";

        /// <summary>A network as read from its file.</summary>
        /// <param name="Name">The file's name, without its extension.</param>
        /// <param name="Written">When the file was last written: another time is another network.</param>
        public sealed record Model(string Name, DateTime Written, PolicyNetwork Network)
        {
            /// <summary>Whether it plays the ball game, rather than only fights.</summary>
            public bool PlaysBall { get; } = LearnedBallBrain.PlaysBall(Network);
        }

        private volatile ImmutableDictionary<string, Model> _models = ImmutableDictionary.Create<string, Model>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The names there are, for messages.</summary>
        public string Names => _models.IsEmpty ? "none" : string.Join(", ", _models.Keys.Order(StringComparer.OrdinalIgnoreCase));

        /// <summary>Reads files that are new or have changed, and forgets those that have gone.</summary>
        public void Refresh()
        {
            if (!Directory.Exists(Folder))
            {
                _models = _models.Clear();
                return;
            }

            var models = ImmutableDictionary.CreateBuilder<string, Model>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.EnumerateFiles(Folder, "*" + Extension))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                try
                {
                    DateTime written = File.GetLastWriteTimeUtc(path);
                    if (_models.TryGetValue(name, out Model? known) && known.Written == written)
                    {
                        models[name] = known;
                        continue;
                    }
                    models[name] = new Model(name, written, PolicyNetwork.Load(path));
                    logManager.LogM(LogLevel.Info, nameof(BotsModule), $"Bot model '{name}' read.");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    logManager.LogM(LogLevel.Warn, nameof(BotsModule), $"Bot model '{name}' not read: {ex.Message}");
                }
            }
            _models = models.ToImmutable();
        }

        /// <summary>The model called <paramref name="name"/>, or the only one there is if no name is given.</summary>
        public bool TryGet(ReadOnlySpan<char> name, out Model model)
        {
            ImmutableDictionary<string, Model> models = _models;
            model = null!;
            if (name.IsEmpty)
            {
                if (models.Count != 1)
                    return false;
                model = models.Values.First();
                return true;
            }
            return models.TryGetValue(name.ToString(), out model!);
        }

        /// <summary>
        /// Why <paramref name="model"/> must not fly <paramref name="ship"/> in <paramref name="world"/>, or null if it may. A network
        /// knows the ship and the settings it was trained with by heart: with others it misses and dies.
        /// </summary>
        public static string? WhyNot(Model model, ReplayController world, ShipType ship)
        {
            if (model.Network.Rules is not ModelRules trained)
                return $"'{model.Name}' does not say what it was trained with";
            // Ball players are trained in the ships of both teams, which differ in little more than their guns.
            if (model.PlaysBall && ship is not (ShipType.Warbird or ShipType.Javelin))
                return $"'{model.Name}' flies only the {ShipType.Warbird} and the {ShipType.Javelin}";
            if (!model.PlaysBall && (int)ship != trained.Ship)
                return $"'{model.Name}' flies only the {(ShipType)trained.Ship}";

            IReadOnlyList<string> differences = trained.Differences(ModelRules.Of(in world.Canonical.GameSettings, trained.Ship));
            if (differences.Count == 0)
                return null;
            const int Most = 3;
            string more = differences.Count > Most ? $" and {differences.Count - Most} more" : "";
            return $"this arena's settings are not those '{model.Name}' was trained with: {string.Join(", ", differences.Take(Most))}{more}";
        }
    }
}
