namespace VoxtaBridge
{
    /// <summary>
    /// When to call out hostile drones (game-free, unit-tested): once when they show up within range (<see cref="SpaceRange"/>, <see cref="PlanetRange"/>), after a
    /// few seconds so the whole wave is counted. Armed again only when none has been in range for <see cref="Quiet"/>
    /// seconds; every drone in range restarts that time, so a running fight gets no second call-out.
    /// </summary>
    public sealed class DroneRules
    {
        public const double SpaceRange = 3000, PlanetRange = 500, Gather = 3, Quiet = 90;
        double? firstSeen, lastSeen;
        bool called;

        /// <param name="now">Seconds.</param>
        /// <param name="inRange">Hostile drones within range now.</param>
        /// <returns>The number to call out, or null.</returns>
        public int? Check(double now, int inRange)
        {
            if (lastSeen is double last && now - last >= Quiet)
            {
                firstSeen = lastSeen = null;
                called = false;
            }
            if (inRange <= 0)
            {
                // gone again before the call-out: start over with the next one
                if (!called) firstSeen = lastSeen = null;
                return null;
            }
            lastSeen = now;
            if (firstSeen == null) firstSeen = now;
            if (called || now - firstSeen.Value < Gather) return null;
            called = true;
            return inRange;
        }
    }
}
