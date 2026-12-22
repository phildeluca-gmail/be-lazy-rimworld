using System.Collections.Generic;
using BeLazy.Food;
using BeLazy.Joy;
using BeLazy.Sleep;
using RimWorld;
using Verse;
using Verse.AI;

namespace BeLazy.Core
{
    // Q222 (bl-architecture.md section 14). A Go to Bed, Get Rec'd or Go Eat
    // pressed on a pawn who is taking a drug is queued behind the drug with
    // vanilla's own Pawn_JobTracker.TryTakeOrderedJob(job, tag, requestQueueing: true).
    // The game's job queue holds the job; this component only remembers which
    // queued jobs are ours so it can (a) refuse a second press while one is
    // waiting, (b) start the order's watch and ended line when the job begins,
    // and (c) log a job that left the queue without running. Polled every 15
    // ticks and only while an entry exists. Not saved: after a load the vanilla
    // queue still holds the job, but nothing here knows it.
    public class QueuedOrders : GameComponent
    {
        public const string KindSleep = "Go to Bed";
        public const string KindJoy = "Get Rec'd";
        public const string KindFood = "Go Eat";

        private const int CheckIntervalTicks = 15;

        private class Entry
        {
            public Pawn pawn;
            public Job job;
            public int jobLoadId;
            public string kind;
            public string orderId;
            public bool watchSleep;
        }

        private readonly List<Entry> entries = new List<Entry>();

        public QueuedOrders(Game game)
        {
        }

        private static QueuedOrders Current_ { get { return Current.Game?.GetComponent<QueuedOrders>(); } }

        // True only when an order of this kind is really still waiting in the
        // pawn's live queue. An entry whose job has started or left the queue
        // is resolved here (logged and dropped), so a stale entry never
        // refuses a valid press, even while the game is paused.
        public static bool IsQueued(Pawn pawn, string kind)
        {
            QueuedOrders q = Current_;
            if (q == null)
            {
                return false;
            }
            for (int i = q.entries.Count - 1; i >= 0; i--)
            {
                Entry e = q.entries[i];
                if (e.pawn != pawn || e.kind != kind)
                {
                    continue;
                }
                if (!q.Resolve(e))
                {
                    return true;
                }
                q.entries.RemoveAt(i);
            }
            return false;
        }

        // Vanilla's own queueing branch of TryTakeOrderedJob (the isDownEvent
        // branch), done directly: TryTakeOrderedJob ignores requestQueueing when
        // pawn.mindState.IsIdle, and a drug taken from JobGiver_IdleJoy carries the
        // Idle tag, which would cut the drug off. Same steps as vanilla: playerForced,
        // pre-toil reservations, jobQueue.EnqueueLast. With queue false this is
        // plain TryTakeOrderedJob.
        public static bool TakeOrderedJob(Pawn pawn, Job job, bool queue)
        {
            if (!queue)
            {
                return pawn.jobs.TryTakeOrderedJob(job);
            }
            job.playerForced = true;
            if (!job.TryMakePreToilReservations(pawn, true))
            {
                pawn.ClearReservationsForJob(job);
                return false;
            }
            pawn.jobs.jobQueue.EnqueueLast(job, JobTag.Misc);
            return true;
        }

        // Call straight after TryTakeOrderedJob(..., requestQueueing: true)
        // returned true. True when the job is waiting in the pawn's queue and is
        // now tracked; false when it is already the current job (the pawn was
        // idle), so the caller starts the order the normal way.
        public static bool TrackIfQueued(Pawn pawn, Job job, string kind, string orderId, string behind, bool watchSleep = true)
        {
            if (pawn.jobs == null || ReferenceEquals(pawn.jobs.curJob, job) || !pawn.jobs.jobQueue.Contains(job))
            {
                return false;
            }
            QueuedOrders q = Current_;
            if (q == null)
            {
                return false;
            }
            q.entries.Add(new Entry { pawn = pawn, job = job, jobLoadId = job.loadID, kind = kind, orderId = orderId, watchSleep = watchSleep });
            Logger.OrderQueued(orderId, pawn, job, behind);
            return true;
        }

        public override void GameComponentTick()
        {
            if (entries.Count == 0 || Find.TickManager.TicksGame % CheckIntervalTicks != 0)
            {
                return;
            }

            for (int i = entries.Count - 1; i >= 0; i--)
            {
                if (Resolve(entries[i]))
                {
                    entries.RemoveAt(i);
                }
            }
        }

        // After a load the vanilla queue still holds the saved jobs but this
        // component is empty. Re-track the ones Be Lazy marked: LayDown with
        // forceSleep (Go to Bed), a forced joy job with ignoreJoyTimeAssignment
        // (Get Rec'd), and a player-forced Ingest of a non-drug (Go Eat; a
        // shift-queued meal of the player's own looks the same and is tracked too).
        // PlaceBedroll carries no marker and is not re-tracked.
        public override void LoadedGame()
        {
            entries.Clear();
            foreach (Pawn pawn in PawnsFinder.AllMapsWorldAndTemporary_Alive)
            {
                JobQueue queue = pawn?.jobs?.jobQueue;
                for (int i = 0; queue != null && i < queue.Count; i++)
                {
                    Job job = queue[i]?.job;
                    if (job == null || job.def == null || !job.playerForced)
                    {
                        continue;
                    }
                    string kind = null;
                    if (job.def == JobDefOf.LayDown && job.forceSleep)
                    {
                        kind = KindSleep;
                    }
                    else if (job.def.joyKind != null && job.ignoreJoyTimeAssignment)
                    {
                        kind = KindJoy;
                    }
                    else if (job.def == JobDefOf.Ingest && !(job.targetA.Thing?.def?.IsDrug ?? false))
                    {
                        kind = KindFood;
                    }
                    if (kind == null)
                    {
                        continue;
                    }
                    string id = Logger.OrderIssued(pawn, "queued " + kind + " order restored after load", "- still waiting in the queue", false);
                    entries.Add(new Entry { pawn = pawn, job = job, jobLoadId = job.loadID, kind = kind, orderId = id, watchSleep = true });
                    Logger.OrderQueued(id, pawn, job, "the pawn's current job (restored after load)");
                }
            }
        }

        // True when the entry is finished (started, or gone) and was logged.
        private bool Resolve(Entry e)
        {
            Pawn pawn = e.pawn;
            if (pawn == null || pawn.Destroyed || pawn.jobs == null)
            {
                Logger.OrderFailedToStart(e.orderId, pawn, "queued, then the pawn was gone before the job started");
                return true;
            }

            Job cur = pawn.jobs.curJob;
            if (cur != null && ReferenceEquals(cur, e.job) && cur.loadID == e.jobLoadId)
            {
                // The drug is done and the queued job is now running.
                Logger.OrderStarted(e.orderId, pawn, e.job);
                if (e.kind == KindSleep)
                {
                    if (e.watchSleep)
                    {
                        ForceSleepWatch.Watch(pawn);
                    }
                }
                else if (e.kind == KindJoy)
                {
                    JoyWatch.Watch(pawn);
                }
                else if (e.kind == KindFood && pawn.needs?.food != null)
                {
                    FoodWatch.Watch(pawn, e.job.loadID, pawn.needs.food.CurLevel);
                }
                return true;
            }

            if (e.job.loadID == e.jobLoadId && pawn.jobs.jobQueue.Contains(e.job))
            {
                return false; // still waiting behind the drug
            }

            // Gone from the queue and not running. The queue is cleared by a
            // new player order (vanilla TryTakeOrderedJob), a draft or a
            // downing; which of those it was is read from the pawn's state,
            // never guessed.
            string state = pawn.Dead ? "pawn dead" : pawn.Downed ? "pawn downed" : pawn.Drafted ? "pawn drafted"
                : pawn.InMentalState ? "pawn in a mental state" : "no cause visible on the pawn";
            Logger.OrderFailedToStart(e.orderId, pawn, "queued job left the queue without running (" + state + "; pawn now "
                + (cur?.def?.defName ?? "idle") + ")");
            return true;
        }
    }
}
