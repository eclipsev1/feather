using System.Collections.Concurrent;

namespace Lightning;

/// <summary>Deterministic memory tests. Uses temporary files and injected clocks only; no user data, network, desktop, or audio.</summary>
static class MemoryChecks
{
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "lightning-memory-checks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RememberRecallAcrossNewStore(root);
            FuzzyAndAssociativeRecall(root);
            ReinforcementStrengthensMemory(root);
            DecayArchivesOldMemory(root);
            CorrectionSupersedesStoredFact(root);
            SecretsAreRejected(root);
            ForgetOperations(root);
            ReminderFiresExactlyOnce(root);
            CapacityArchivesWeakest(root);
            CorruptJsonRecovers(root);
            ConcurrentEncodeRecallIsSafe(root);
            PromptContextIsRelevantAndBounded(root);
            ContextBreaksRecallTies(root);
            MemorySkillCommandParsing(root);
            MemorySkillReminderParsing(root);
            PassiveObservationIsConservative(root);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static void RememberRecallAcrossNewStore(string root)
    {
        const string test = nameof(RememberRecallAcrossNewStore);
        var clock = Clock();
        string path = Path.Combine(root, "reload.json");
        using (var store = new MemoryStore(path, clock.Now))
        {
            var result = store.Remember("My sister's name is Maya", MemoryKind.Semantic);
            Check(result.Accepted && result.Status == MemoryEncodeStatus.Stored, test, "initial remember was not stored: " + result.Status);
            Check(result.Item.Subject == "name:sister", test, "unexpected subject: " + result.Item.Subject);
            store.Flush();
        }

        using var reloaded = new MemoryStore(path, clock.Now);
        Check(reloaded.WorkingMemory().Count == 0, test, "working memory leaked across store instances");
        var hits = reloaded.Recall("sister name", 5);
        Check(hits.Count != 0, test, "reloaded store did not recall anything");
        Check(hits[0].Item.Text.Contains("Maya", StringComparison.Ordinal), test, "top hit was not Maya: " + hits[0].Item.Text);
        Check(hits[0].Age.Length != 0 && hits[0].Score > 0, test, "hit lacks age or score");
        Check(reloaded.WorkingMemory().FirstOrDefault()?.Id == hits[0].Item.Id, test, "recall did not prime the session working-memory set");

        using (var crossInstance = new MemoryStore(path, clock.Now))
        {
            crossInstance.Remember("Maya likes astronomy", MemoryKind.Semantic);
            crossInstance.Flush();
        }
        reloaded.Reload();
        Check(reloaded.Recall("astronomy", 3).Any(h => h.Item.Text.Contains("astronomy", StringComparison.OrdinalIgnoreCase)), test, "Reload did not pick up another instance's write");
    }

    static void FuzzyAndAssociativeRecall(string root)
    {
        const string test = nameof(FuzzyAndAssociativeRecall);
        var clock = Clock();
        using var store = NewStore(root, "fuzzy.json", clock);
        store.Remember("I drink chamomile tea before bed", MemoryKind.Semantic, importance: 0.7);
        store.Remember("The quarterly budget spreadsheet is due Friday", MemoryKind.Semantic, importance: 0.7);
        var fuzzy = store.Recall("camomile tea", 5);
        Check(fuzzy.Count != 0, test, "misspelled associative recall returned nothing");
        Check(fuzzy[0].Item.Text.Contains("chamomile", StringComparison.OrdinalIgnoreCase), test, "misspelled query ranked wrong memory first: " + fuzzy[0].Item.Text);

        using var associatedStore = NewStore(root, "associative.json", clock);
        associatedStore.Remember("My sister's name is Alexandra", MemoryKind.Semantic);
        associatedStore.Remember("Alexandra lent me the blue notebook", MemoryKind.Episodic, importance: 0.65);
        var hits = associatedStore.Recall("my sister name", 5);
        Check(hits.Any(h => h.Item.Text.Contains("notebook", StringComparison.OrdinalIgnoreCase)), test,
            "spreading activation did not surface the notebook episode: " + string.Join(" | ", hits.Select(h => h.Item.Text)));
        Check(hits.Any(h => h.ViaAssociation && h.Item.Text.Contains("notebook", StringComparison.OrdinalIgnoreCase)), test,
            "notebook episode was not marked as associationally activated");
    }

    static void ReinforcementStrengthensMemory(string root)
    {
        const string test = nameof(ReinforcementStrengthensMemory);
        var clock = Clock();
        using var store = NewStore(root, "reinforce.json", clock);
        var first = store.Remember("I prefer tea in the morning", MemoryKind.Semantic, importance: 0.6);
        var before = store.Get(first.Item.Id);
        clock.Advance(TimeSpan.FromDays(10));
        var second = store.Remember("I prefer tea in the morning", MemoryKind.Semantic, importance: 0.6);
        var after = store.Get(first.Item.Id);
        Check(second.Status == MemoryEncodeStatus.Reinforced, test, "repeat was not reinforced: " + second.Status);
        Check(after.ReinforceCount == 1, test, "unexpected reinforce count: " + after.ReinforceCount);
        Check(after.Strength > before.Strength, test, $"strength did not increase: before={before.Strength:F3}, after={after.Strength:F3}");
        Check(after.HalfLifeDays > before.HalfLifeDays, test, $"half-life did not grow: before={before.HalfLifeDays:F2}, after={after.HalfLifeDays:F2}");
    }

    static void DecayArchivesOldMemory(string root)
    {
        const string test = nameof(DecayArchivesOldMemory);
        var clock = Clock();
        using var store = NewStore(root, "decay.json", clock);
        var stored = store.Remember("A passing low-importance errand happened once", MemoryKind.Episodic,
            importance: 0.1, confidence: 0.45, source: "passive-test");
        Check(stored.Accepted, test, "low-importance memory was not stored");
        clock.Advance(TimeSpan.FromDays(90));
        store.Recall("completely unrelated xyzzy", 1);
        var item = store.Get(stored.Item.Id);
        Check(item != null, test, "decayed memory was deleted instead of archived");
        Check(item.Archived, test, "weak old memory was not archived");
        Check(store.ActiveCount == 0, test, "archived memory still counted active");
    }

    static void CorrectionSupersedesStoredFact(string root)
    {
        const string test = nameof(CorrectionSupersedesStoredFact);
        var clock = Clock();
        using var store = NewStore(root, "correction.json", clock);
        Check(!MemorySkill.TryHandle("actually my sister's name is Zoe", true, store, out _, out _), test, "correction without a stored subject was swallowed");
        Check(MemorySkill.TryHandle("remember that my sisters name is Emma", true, store, out _, out _), test, "initial sister fact was not handled");
        var original = store.Snapshot().Single(i => i.Text.Contains("Emma", StringComparison.Ordinal));
        Check(MemorySkill.TryHandle("actually my sister's name is Maya", true, store, out string spoken, out _), test, "correction was not handled");
        Check(spoken.Contains("correct", StringComparison.OrdinalIgnoreCase) || spoken.Contains("strengthen", StringComparison.OrdinalIgnoreCase), test, "unnatural correction reply: " + spoken);
        var old = store.Get(original.Id);
        Check(old.Archived && old.SupersededBy.Length != 0, test, "old contradictory fact was not retired");
        var hits = store.Recall("sister name", 5);
        Check(hits.Any(h => h.Item.Text.Contains("Maya", StringComparison.Ordinal)), test, "corrected fact was not recalled");
        Check(!hits.Any(h => h.Item.Text.Contains("Emma", StringComparison.Ordinal)), test, "superseded fact still recalled by default");
        Check(MemorySkill.TryHandle("correction, my sister's name is Zoe", true, store, out _, out _), test, "explicit correction form was not handled");
        var correctedAgain = store.Recall("sister name", 5);
        Check(correctedAgain.Any(h => h.Item.Text.Contains("Zoe", StringComparison.Ordinal)), test, "second correction was not recalled");
        Check(!correctedAgain.Any(h => h.Item.Text.Contains("Maya", StringComparison.Ordinal)), test, "newly superseded fact still recalled by default");
    }

    static void SecretsAreRejected(string root)
    {
        const string test = nameof(SecretsAreRejected);
        var clock = Clock();
        using var store = NewStore(root, "secrets.json", clock);
        var secrets = new[]
        {
            "my password is hunter2",
            "my api key is abcdefgh12345678",
            "my ssn is 123-45-6789",
            "my card number is 4111 1111 1111 1111",
            "my otp is 123456",
            "123456 is my otp",
            "my bank account number is 123456789",
            "my iban is gb29nwbk60161331926819",
            "hunter2 is my password",
            "the password hunter2 is needed",
            "abcdef123456 is my api key",
            "use Bearer abcdef1234567890 for access",
            "my aws secret access key is abcdef1234567890",
            "remember this token aB3dE5fG7hI9jK1lM2nO4pQ6"
        };
        for (int secretIndex = 0; secretIndex < secrets.Length; secretIndex++)
        {
            var result = store.Remember(secrets[secretIndex]);
            Check(result.Status == MemoryEncodeStatus.RejectedSecret, test, "secret shape was not rejected at index " + secretIndex);
            Check(!result.Message.Contains("hunter2", StringComparison.OrdinalIgnoreCase), test, "rejection leaked a secret value");
        }
        Check(store.ActiveCount == 0, test, "a rejected secret became active");
        Check(store.Remember("ordinary metadata fact", cues: new[] { "api key abcdef123456" }).Status == MemoryEncodeStatus.RejectedSecret,
            test, "secret in cue metadata was not rejected");
        Check(store.Remember("ordinary context fact", context: "my password is hunter2").Status == MemoryEncodeStatus.RejectedSecret,
            test, "secret in context metadata was not rejected");
        var tooLarge = store.Remember(new string('x', MemoryStore.MaxTextChars + 1));
        Check(tooLarge.Status == MemoryEncodeStatus.RejectedTooLarge && !tooLarge.Accepted, test, "oversized memory was not rejected cleanly");
        Check(store.ActiveCount == 0, test, "oversized memory became active");
        Check(store.Remember("the api key rotation meeting is Friday").Accepted, test, "ordinary api-key rotation speech was mistaken for a secret");
        Check(store.Remember("the access token expiration policy was updated").Accepted, test, "ordinary access-token policy speech was mistaken for a secret");
        Check(store.Remember("the password requirements are eight characters").Accepted, test, "ordinary password-policy speech was mistaken for a secret");
    }

    static void ForgetOperations(string root)
    {
        const string test = nameof(ForgetOperations);
        var clock = Clock();
        using var store = NewStore(root, "forget.json", clock);
        var alpha = store.Remember("alpha fact about telescopes");
        store.Remember("beta fact about bicycles");
        store.Remember("gamma fact about gardens");
        Check(store.ForgetById(alpha.Item.Id) == 1, test, "forget by id did not return 1");
        Check(store.Get(alpha.Item.Id) == null, test, "forget by id left item readable");
        Check(store.ForgetByQuery("beta bicycles") == 1, test, "forget by query did not remove the top match");
        string backupPath = Path.Combine(root, "forget.json.bak");
        Check(!File.Exists(backupPath) || !File.ReadAllText(backupPath).Contains("beta fact", StringComparison.Ordinal), test, "forget left the removed memory in the rolling backup");

        store.Recall("gamma gardens", 2);
        Check(store.ForgetLast() == 1, test, "forget last did not remove the last referenced memory");
        Check(store.Recall("gamma gardens", 2).Count == 0, test, "last referenced memory remained recallable");

        var stored = store.Remember("stored-only temporary fact");
        Check(store.ForgetLastStored() == 1, test, "forget last stored failed");
        Check(store.Get(stored.Item.Id) == null, test, "last stored memory remained");

        var pinned = store.Remember("pinned fact about the workshop", pinned: true);
        store.Remember("unpinned one");
        store.Remember("unpinned two");
        int cleared = store.ForgetAllNonPinned();
        Check(cleared == 2, test, "forget all non-pinned returned " + cleared);
        Check(store.Get(pinned.Item.Id) != null, test, "forget all removed a pinned memory");
        Check(store.ActiveCount == 1, test, "unexpected active count after clear: " + store.ActiveCount);

        using (var archivalStore = NewStore(root, "forget-archived.json", clock, capacity: 1))
        {
            var old = archivalStore.Remember("archived obsolete zebra memory", importance: 0.1);
            archivalStore.Remember("strong replacement memory", importance: 0.95);
            Check(archivalStore.Get(old.Item.Id).Archived, test, "test setup did not archive the weaker memory");
            Check(archivalStore.ForgetByQuery("obsolete zebra") == 1, test, "forget by query could not remove an archived memory");
            Check(archivalStore.Get(old.Item.Id) == null, test, "archived memory remained after explicit forget");
        }
    }

    static void ReminderFiresExactlyOnce(string root)
    {
        const string test = nameof(ReminderFiresExactlyOnce);
        var clock = Clock();
        string path = Path.Combine(root, "reminder.json");
        DateTime due = clock.Utc.AddMinutes(10);
        using (var store = new MemoryStore(path, clock.Now))
        {
            var result = store.AddReminder("stretch", due);
            Check(result.Accepted && result.Item.Kind == MemoryKind.Prospective, test, "reminder was not prospective");
            Check(store.DueReminders(clock.Utc.AddMinutes(9)).Count == 0, test, "reminder fired early");
            var dueOnce = store.DueReminders(clock.Utc.AddMinutes(10));
            Check(dueOnce.Count == 1 && dueOnce[0].Text == "stretch", test, "reminder did not fire at due time");
            Check(store.DueReminders(clock.Utc.AddMinutes(11)).Count == 0, test, "reminder fired twice");
            store.Flush();
        }
        using var reloaded = new MemoryStore(path, clock.Now);
        Check(reloaded.DueReminders(clock.Utc.AddDays(1)).Count == 0, test, "fired reminder resurrected after reload");

        using var rescheduleStore = NewStore(root, "reminder-reschedule.json", clock);
        DateTime firstDue = clock.Utc.AddMinutes(30);
        var first = rescheduleStore.AddReminder("water the orchid", firstDue);
        var rescheduled = rescheduleStore.AddReminder("water the orchid", firstDue.AddMinutes(15));
        Check(rescheduled.Item.Id == first.Item.Id, test, "rescheduling created a duplicate pending reminder");
        Check(rescheduled.Item.ExpiresUtc == firstDue.AddMinutes(15), test, "rescheduled reminder kept the old due time");
        Check(rescheduleStore.Snapshot().Count(i => i.Text == "water the orchid") == 1, test, "rescheduling duplicated reminder storage");
        Check(rescheduleStore.DueReminders(firstDue.AddMinutes(15)).Count == 1, test, "rescheduled reminder did not fire");
        var repeated = rescheduleStore.AddReminder("water the orchid", firstDue.AddDays(1));
        Check(repeated.Item.Id != first.Item.Id, test, "a repeated reminder after firing reused the fired reminder");
        Check(rescheduleStore.Snapshot().Count(i => i.Text == "water the orchid") == 2, test, "repeated fired reminder was not stored as a new occurrence");
    }

    static void CapacityArchivesWeakest(string root)
    {
        const string test = nameof(CapacityArchivesWeakest);
        var clock = Clock();
        using var store = NewStore(root, "capacity.json", clock, capacity: 4);
        var pinned = store.Remember("pinned stable memory", importance: 0.4, pinned: true);
        for (int i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            store.Remember("capacity candidate " + i + " ordinary memory", importance: 0.4);
        }
        Check(store.ActiveCount <= 4, test, "active cap exceeded: " + store.ActiveCount);
        Check(store.ArchivedCount >= 2, test, "overflowing memories were not archived; archived=" + store.ArchivedCount);
        Check(store.Get(pinned.Item.Id) is { Archived: false }, test, "pinned memory was pruned");
    }

    static void CorruptJsonRecovers(string root)
    {
        const string test = nameof(CorruptJsonRecovers);
        var clock = Clock();
        string path = Path.Combine(root, "corrupt.json");
        File.WriteAllText(path, "{ this is not valid json");
        using (var store = new MemoryStore(path, clock.Now))
        {
            Check(store.ActiveCount == 0, test, "corrupt file produced phantom memories");
            var result = store.Remember("recoverable fact");
            Check(result.Accepted, test, "store could not save after corrupt load");
            store.Flush();
        }
        string backupPath = path + ".bak";
        File.Copy(path, backupPath, overwrite: true);
        using (var reloaded = new MemoryStore(path, clock.Now))
        {
            Check(reloaded.Recall("recoverable", 2).Count == 1, test, "memory did not survive recovery save");
            reloaded.Flush();
        }

        File.WriteAllText(path, "{ corrupt again");
        using (var fallback = new MemoryStore(path, clock.Now))
        {
            Check(fallback.Recall("recoverable", 2).Count == 1, test, "valid backup was not used after main JSON corruption");
            fallback.Flush();
        }
    }

    static void ConcurrentEncodeRecallIsSafe(string root)
    {
        const string test = nameof(ConcurrentEncodeRecallIsSafe);
        var clock = Clock();
        using var store = NewStore(root, "concurrent.json", clock, capacity: 200);
        var exceptions = new ConcurrentQueue<Exception>();
        Parallel.For(0, 60, i =>
        {
            try
            {
                if (i % 3 == 0) store.Remember("concurrent memory " + i + " about topic" + (i % 7), importance: 0.4);
                else if (i % 3 == 1) store.Recall("topic" + (i % 7), 3);
                else store.Snapshot(includeArchived: true);
            }
            catch (Exception ex)
            {
                exceptions.Enqueue(ex);
            }
        });
        Check(exceptions.IsEmpty, test, exceptions.TryDequeue(out Exception first) ? first.ToString() : "unknown parallel failure");
        Check(store.ActiveCount > 0, test, "parallel encodes produced no active memories");
    }

    static void PromptContextIsRelevantAndBounded(string root)
    {
        const string test = nameof(PromptContextIsRelevantAndBounded);
        var clock = Clock();
        using var store = NewStore(root, "prompt.json", clock);
        store.Remember("I prefer concise commit messages", MemoryKind.Semantic, confidence: 0.86);
        store.Remember("The grocery list has apples and pears", MemoryKind.Semantic);
        string prompt = store.PromptContext("concise commit messages", 320);
        Check(prompt.Length <= 320, test, "prompt exceeded max chars: " + prompt.Length);
        Check(prompt.Contains("concise commit messages", StringComparison.OrdinalIgnoreCase), test, "prompt omitted relevant memory: " + prompt);
        Check(!prompt.Contains("apples", StringComparison.OrdinalIgnoreCase), test, "prompt included irrelevant memory: " + prompt);
        Check(prompt.Contains("confidence", StringComparison.OrdinalIgnoreCase), test, "prompt lacks confidence framing: " + prompt);
        Check(prompt.Contains("today", StringComparison.OrdinalIgnoreCase) || prompt.Contains("just now", StringComparison.OrdinalIgnoreCase), test, "prompt lacks age framing: " + prompt);
        string tightlyBounded = store.PromptContext("concise commit messages", 140);
        Check(tightlyBounded.Length <= 140, test, "tight prompt exceeded max chars: " + tightlyBounded.Length);
        Check(tightlyBounded.Length != 0, test, "tight prompt dropped a truncatable relevant memory");
    }

    static void ContextBreaksRecallTies(string root)
    {
        const string test = nameof(ContextBreaksRecallTies);
        var clock = Clock();
        using var store = NewStore(root, "context.json", clock);
        store.Remember("deployment notes for alpha backend", MemoryKind.Episodic, importance: 0.7, confidence: 0.8, context: "coding");
        clock.Advance(TimeSpan.FromSeconds(1));
        store.Remember("deployment notes for alpha browser", MemoryKind.Episodic, importance: 0.7, confidence: 0.8, context: "browsing");
        var hits = store.Recall("deployment notes alpha", 2, context: "coding");
        Check(hits.Count != 0 && hits[0].Item.Text.Contains("backend", StringComparison.Ordinal), test,
            "matching context did not break the recall tie: " + string.Join(" | ", hits.Select(h => h.Item.Text + " score=" + h.Score)));
    }

    static void MemorySkillCommandParsing(string root)
    {
        const string test = nameof(MemorySkillCommandParsing);
        var clock = Clock();
        using var store = NewStore(root, "skill.json", clock);

        void Say(string text)
        {
            Check(MemorySkill.TryHandle(text, true, store, out string reply, out string overlay), test, "not handled: " + text);
            Check(reply.Length != 0 && overlay.StartsWith("memory:", StringComparison.Ordinal), test, "missing reply/overlay for: " + text);
        }

        Say("remember that my favorite color is blue");
        Say("remember when we deployed the first build");
        Say("remember how I like pull requests small");
        Say("don't forget that the rent is due on Friday");
        Say("make a note that the garage door sticks");
        Say("remember that my name is Sam");

        var snapshot = store.Snapshot();
        Check(snapshot.Count(i => i.Kind == MemoryKind.Semantic) >= 4, test, "semantic commands missing");
        Check(snapshot.Any(i => i.Kind == MemoryKind.Episodic && i.Text.StartsWith("when", StringComparison.OrdinalIgnoreCase)), test, "when payload was not episodic");
        Check(snapshot.Any(i => i.Kind == MemoryKind.Procedural && i.Text.StartsWith("how", StringComparison.OrdinalIgnoreCase)), test, "how payload was not procedural");

        Check(MemorySkill.TryHandle("what do you remember about my favorite color?", true, store, out string answer, out _), test, "color recall question not handled");
        Check(answer.Contains("blue", StringComparison.OrdinalIgnoreCase), test, "color answer did not use memory: " + answer);
        Check(MemorySkill.TryHandle("do you remember my favorite color?", true, store, out answer, out _), test, "do-you-remember form not handled");
        Check(answer.Contains("blue", StringComparison.OrdinalIgnoreCase), test, "do-you-remember answer missed blue: " + answer);
        Check(MemorySkill.TryHandle("what did I tell you about my favorite color?", true, store, out answer, out _), test, "what-did-I-tell-you form not handled");
        Check(answer.Contains("blue", StringComparison.OrdinalIgnoreCase), test, "what-did-I-tell-you answer missed blue: " + answer);
        Check(MemorySkill.TryHandle("what's my favorite color?", true, store, out answer, out _), test, "direct favorite-color question not handled");
        Check(answer.Contains("blue", StringComparison.OrdinalIgnoreCase), test, "direct favorite-color answer missed blue: " + answer);
        Check(MemorySkill.TryHandle("what's my name?", true, store, out answer, out _), test, "name question not handled");
        Check(answer.Contains("Sam", StringComparison.Ordinal), test, "name answer did not say Sam: " + answer);
        Check(MemorySkill.TryHandle("what do you know about me?", true, store, out answer, out _), test, "about-me question not handled");
        Check(answer.Contains("Sam", StringComparison.Ordinal) || answer.Contains("blue", StringComparison.OrdinalIgnoreCase), test, "about-me answer used no stored memory: " + answer);

        Say("remember that the purple elephant is temporary");
        Say("forget about purple elephant");
        Check(store.Recall("purple elephant", 3).Count == 0, test, "forget about left memory recallable");
        Say("remember that the temporary orbital fact exists");
        Say("forget that");
        Check(store.Recall("temporary orbital fact", 3).Count == 0, test, "forget that did not remove the most recent memory");
        Say("forget everything");
        Check(store.ActiveCount == 0, test, "forget everything left active unpinned memories");
        Check(MemorySkill.TryHandle("what do you remember about quantum knitting?", true, store, out string emptyAnswer, out _), test, "empty recall question not handled");
        Check(emptyAnswer.Contains("don't have", StringComparison.OrdinalIgnoreCase), test, "empty recall invented or dodged instead of admitting none: " + emptyAnswer);

        Check(!MemorySkill.TryHandle("open notepad", true, store, out _, out _), test, "open notepad swallowed as memory");
        Check(!MemorySkill.TryHandle("play 2048", true, store, out _, out _), test, "play 2048 swallowed as memory");
        Check(!MemorySkill.TryHandle("what time is it", true, store, out _, out _), test, "time question swallowed as memory");
        Check(!MemorySkill.TryHandle("remember that partial commands should wait", false, store, out _, out _), test, "partial memory command was executed");
        Check(MemorySkill.TryHandle("remember that my password is hunter2", true, store, out string secretReply, out _), test, "secret memory command was not intercepted");
        Check(!secretReply.Contains("hunter2", StringComparison.OrdinalIgnoreCase), test, "secret command reply echoed the secret: " + secretReply);
        Check(store.Recall("hunter2", 3).Count == 0, test, "secret command became recallable");
    }

    static void PassiveObservationIsConservative(string root)
    {
        const string test = nameof(PassiveObservationIsConservative);
        var clock = Clock();
        using var store = NewStore(root, "observe.json", clock);

        var first = MemorySkill.Observe("my name is Riley", true, store, "passive-test");
        Check(first.Accepted, test, "name observation was not stored: " + first.Status);
        Check(first.Item.Subject == "user:name", test, "name observation subject wrong: " + first.Item.Subject);
        int count = store.ActiveCount;
        var repeat = MemorySkill.Observe("my name is Riley", true, store, "passive-test");
        Check(repeat.Status == MemoryEncodeStatus.Reinforced, test, "repeat passive fact was duplicated instead of reinforced: " + repeat.Status);
        Check(store.ActiveCount == count, test, "repeat passive fact increased active count");

        var positives = new[]
        {
            "I prefer quiet notifications",
            "my sister's name is Maya",
            "I work at Northwind",
            "I live in Seattle",
            "I'm working on the memory module",
            "I finished the invoice"
        };
        foreach (string text in positives)
        {
            var observed = MemorySkill.Observe(text, true, store, "passive-test", context: "test-context");
            Check(observed.Accepted, test, "positive observation skipped: " + text + " status=" + observed.Status);
        }
        Check(store.Snapshot().Any(i => i.Kind == MemoryKind.Episodic && i.Text.Contains("invoice", StringComparison.OrdinalIgnoreCase)), test, "completed task was not episodic");

        int before = store.ActiveCount;
        var negatives = new[]
        {
            "open notepad",
            "play 2048",
            "what time is it",
            "do I prefer tea?",
            "click the save button"
        };
        foreach (string text in negatives)
        {
            var observed = MemorySkill.Observe(text, true, store, "passive-test");
            Check(!observed.Accepted, test, "false positive observation stored: " + text);
        }
        Check(!MemorySkill.Observe("my name is Partial", false, store, "passive-test").Accepted, test, "partial utterance was observed");
        Check(!MemorySkill.Observe("my password is hunter2", true, store, "passive-test").Accepted, test, "secret observation was accepted");
        Check(store.ActiveCount == before, test, "negative passive observations changed memory count");
    }

    static void MemorySkillReminderParsing(string root)
    {
        const string test = nameof(MemorySkillReminderParsing);
        var clock = Clock();
        using var store = NewStore(root, "skill-reminders.json", clock);

        void Say(string text)
        {
            Check(MemorySkill.TryHandle(text, true, store, out string reply, out string overlay), test, "not handled: " + text);
            Check(reply.Length != 0 && overlay.StartsWith("memory:", StringComparison.Ordinal), test, "missing reply/overlay for: " + text);
        }

        Say("remind me to stretch in 10 minutes");
        Say("remind me to call mom at 3pm");
        Say("remind me to check builds at 15:30");
        Say("remind me to water plants tomorrow at 9");
        Say("remind me to close tickets tonight");
        Say("remind me to save when I open chrome");

        var reminders = store.Snapshot().Where(i => i.Kind == MemoryKind.Prospective).ToList();
        Check(reminders.Count == 6, test, "expected 6 prospective reminders, got " + reminders.Count);
        var stretch = reminders.Single(i => i.Text == "stretch");
        Check(stretch.ExpiresUtc != null, test, "relative reminder lacks due time");
        double error = Math.Abs((stretch.ExpiresUtc.Value - clock.Utc.AddMinutes(10)).TotalSeconds);
        Check(error < 2, test, "relative reminder due time error seconds: " + error);
        Check(reminders.Single(i => i.Text == "call mom").ExpiresUtc != null, test, "3pm reminder lacks due time");
        Check(reminders.Single(i => i.Text == "check builds").ExpiresUtc != null, test, "15:30 reminder lacks due time");
        Check(reminders.Single(i => i.Text == "water plants").ExpiresUtc != null, test, "tomorrow reminder lacks due time");
        Check(reminders.Single(i => i.Text == "close tickets").ExpiresUtc != null, test, "tonight reminder lacks due time");
        var save = reminders.Single(i => i.Text == "save");
        Check(save.ExpiresUtc == null && save.Trigger == "open:chrome", test, "trigger reminder wrong: trigger=" + save.Trigger + ", expires=" + save.ExpiresUtc);

        int before = reminders.Count;
        Check(MemorySkill.TryHandle("remind me to call mom at half past six", true, store, out string unclear, out _), test, "unparseable time was not handled");
        Check(unclear.Contains("couldn't understand", StringComparison.OrdinalIgnoreCase), test, "unparseable time did not ask clearly: " + unclear);
        Check(store.Snapshot().Count(i => i.Kind == MemoryKind.Prospective) == before, test, "unparseable time faked a schedule");
        Check(MemorySkill.TryHandle("remind me to phone the bank", true, store, out string when, out _), test, "missing time was not handled");
        Check(when.StartsWith("When should", StringComparison.OrdinalIgnoreCase), test, "missing time did not ask when: " + when);
        Check(store.Snapshot().Count(i => i.Kind == MemoryKind.Prospective) == before, test, "missing time stored a fake schedule");

        var fired = store.TriggerReminders("open chrome");
        Check(fired.Count == 1 && fired[0].Text == "save", test, "trigger reminder did not fire once");
        Check(store.TriggerReminders("open chrome").Count == 0, test, "trigger reminder fired twice");
    }

    static TestClock Clock()
    {
        return new TestClock(new DateTime(2026, 2, 20, 18, 0, 0, DateTimeKind.Utc));
    }

    static MemoryStore NewStore(string root, string file, TestClock clock, int capacity = MemoryStore.DefaultCapacity)
    {
        return new MemoryStore(Path.Combine(root, file), clock.Now, capacity);
    }

    static void Check(bool condition, string test, string detail)
    {
        if (!condition) throw new InvalidOperationException("MemoryChecks." + test + ": " + detail);
    }

    sealed class TestClock
    {
        public TestClock(DateTime utc)
        {
            Utc = utc;
        }

        public DateTime Utc { get; private set; }
        public DateTime Now() => Utc;
        public void Advance(TimeSpan span) => Utc = Utc.Add(span);
    }
}
