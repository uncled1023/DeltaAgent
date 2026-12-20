namespace Delta.Agent.Tests;

/// <summary>
/// The tables as Delta made them before EF Core, word for word from the code each area's move removed (with every later
/// ALTER applied), for the conversion's tests (docs/data.md). Rows in the tests are made up; nothing here is from a real
/// database.
/// </summary>
public static class OldSchemas
{
    /// <summary>Itineraries.cs, before the move: bookings, what changed, and what was read for them.</summary>
    public const string Bookings = """
        CREATE TABLE IF NOT EXISTS bookings (
            id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, status TEXT NOT NULL,
            provider TEXT NOT NULL, title TEXT NOT NULL, confirmation TEXT NOT NULL, flight_number TEXT,
            start TEXT NOT NULL, end TEXT, start_utc INTEGER NOT NULL, end_utc INTEGER,
            from_place TEXT NOT NULL, to_place TEXT NOT NULL, address TEXT NOT NULL, details TEXT NOT NULL,
            account TEXT NOT NULL, message_id TEXT NOT NULL, thread_id TEXT NOT NULL, updated TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS bookings_start ON bookings (start_utc);
        CREATE TABLE IF NOT EXISTS booking_changes (id INTEGER PRIMARY KEY AUTOINCREMENT, start_utc INTEGER NOT NULL,
            title TEXT NOT NULL, message TEXT NOT NULL, created TEXT NOT NULL, sent INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS booking_emails (message_id TEXT PRIMARY KEY, found INTEGER NOT NULL, checked TEXT NOT NULL,
            version INTEGER NOT NULL DEFAULT 1);
        ALTER TABLE bookings ADD COLUMN norm_title TEXT;
        ALTER TABLE bookings ADD COLUMN source TEXT NOT NULL DEFAULT 'email';
        CREATE INDEX IF NOT EXISTS bookings_source ON bookings (source, start_utc);
        ALTER TABLE bookings ADD COLUMN user_fields TEXT;
        """;

    /// <summary>Itineraries.cs, the senders kept since (an older install has none).</summary>
    public const string BookingSenders = """
        CREATE TABLE IF NOT EXISTS booking_senders (sender TEXT PRIMARY KEY, bookings INTEGER NOT NULL, last TEXT NOT NULL);
        """;

    /// <summary>FlightStatus.cs and TravelNotices.cs, before the move.</summary>
    public const string Flights = """
        CREATE TABLE IF NOT EXISTS flight_status (
            booking_id INTEGER PRIMARY KEY, status TEXT NOT NULL, gate TEXT NOT NULL, terminal TEXT NOT NULL,
            departs TEXT NOT NULL, arrives TEXT NOT NULL, summary TEXT NOT NULL, source TEXT NOT NULL, updated TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS travel_notices (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    /// <summary>CalendarPlans.cs, before the move.</summary>
    public const string CalendarKinds = """
        CREATE TABLE IF NOT EXISTS calendar_kinds (hash TEXT PRIMARY KEY, kind TEXT NOT NULL, read TEXT NOT NULL);
        """;

    /// <summary>TripPlanner.cs, before the move.</summary>
    public const string TripTakes = """
        CREATE TABLE IF NOT EXISTS trip_takes (trip_key TEXT PRIMARY KEY, hash TEXT NOT NULL, notes TEXT NOT NULL, created TEXT NOT NULL);
        """;

    /// <summary>CardTerms.cs, before the move.</summary>
    public const string CardTerms = """
        CREATE TABLE IF NOT EXISTS card_terms (card TEXT PRIMARY KEY, apr REAL, promo_apr REAL, promo_ends TEXT, promo_kind TEXT NOT NULL,
            promo_balance REAL, note TEXT NOT NULL, updated TEXT NOT NULL);
        """;

    /// <summary>Geo.cs, before the move.</summary>
    public const string Geo = """
        CREATE TABLE IF NOT EXISTS geocache (query TEXT PRIMARY KEY, lat REAL, lon REAL, found INTEGER NOT NULL, fetched TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS routecache (key TEXT PRIMARY KEY, minutes INTEGER, km REAL, found INTEGER NOT NULL, fetched TEXT NOT NULL);
        """;

    /// <summary>Insights.cs, before the move.</summary>
    public const string Insights = """
        CREATE TABLE IF NOT EXISTS insights (
            id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL UNIQUE, kind TEXT NOT NULL, severity TEXT NOT NULL,
            title TEXT NOT NULL, detail TEXT NOT NULL, at TEXT, person TEXT, link TEXT, expires TEXT,
            status TEXT NOT NULL DEFAULT 'active', created TEXT NOT NULL, updated TEXT NOT NULL, seen TEXT NOT NULL,
            notified TEXT, reaction TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_insights_status ON insights(status, kind);
        CREATE TABLE IF NOT EXISTS insight_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        ALTER TABLE insights ADD COLUMN snoozed_until TEXT;
        ALTER TABLE insights ADD COLUMN card TEXT;
        ALTER TABLE insights ADD COLUMN label TEXT;
        """;

    /// <summary>LocalModelWatch.cs, before the move.</summary>
    public const string LocalModelWatch = """
        CREATE TABLE IF NOT EXISTS local_models_down (url TEXT PRIMARY KEY, since TEXT NOT NULL);
        """;

    /// <summary>Routines.cs, before the move.</summary>
    public const string Routines = """
        CREATE TABLE IF NOT EXISTS routines (
            id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, what TEXT NOT NULL, minutes INTEGER NOT NULL, days TEXT NOT NULL,
            created TEXT NOT NULL, suggestion_id INTEGER, removed INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS routine_runs (routine_id INTEGER NOT NULL, day TEXT NOT NULL, at TEXT NOT NULL, result TEXT NOT NULL,
            PRIMARY KEY (routine_id, day));
        """;

    /// <summary>Watches.cs, before the move.</summary>
    public const string Watches = """
        CREATE TABLE IF NOT EXISTS watches (
            id INTEGER PRIMARY KEY AUTOINCREMENT, what TEXT NOT NULL, created TEXT NOT NULL, until TEXT NOT NULL,
            since TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'active', hits INTEGER NOT NULL DEFAULT 0
        );
        """;

    /// <summary>MailTriage.cs, before the move: the triaged emails (as first made, then each column added), folders, sent mail.</summary>
    public const string Mail = """
        CREATE TABLE IF NOT EXISTS emails (
            account TEXT NOT NULL, uid_validity INTEGER NOT NULL, uid INTEGER NOT NULL,
            thread_id TEXT, date TEXT NOT NULL, from_name TEXT, from_address TEXT, known INTEGER NOT NULL DEFAULT 0,
            subject TEXT, bulk INTEGER NOT NULL DEFAULT 0, needs_reply INTEGER NOT NULL DEFAULT 0, urgency TEXT,
            summary TEXT, commitment TEXT, due TEXT, itinerary INTEGER NOT NULL DEFAULT 0, replied INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (account, uid_validity, uid)
        );
        CREATE INDEX IF NOT EXISTS ix_emails_date ON emails(date);
        CREATE INDEX IF NOT EXISTS ix_emails_thread ON emails(account, thread_id);
        CREATE TABLE IF NOT EXISTS mail_state (account TEXT NOT NULL, folder TEXT NOT NULL, uid_validity INTEGER NOT NULL, last_uid INTEGER NOT NULL,
            PRIMARY KEY (account, folder));
        ALTER TABLE emails ADD COLUMN message_id TEXT;
        ALTER TABLE emails ADD COLUMN subject_norm TEXT;
        ALTER TABLE emails ADD COLUMN labeled INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE emails ADD COLUMN person TEXT;
        ALTER TABLE emails ADD COLUMN refs TEXT;
        ALTER TABLE emails ADD COLUMN meeting INTEGER;
        ALTER TABLE emails ADD COLUMN meeting_done INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE emails ADD COLUMN addressed TEXT;
        ALTER TABLE emails ADD COLUMN deadline TEXT;
        CREATE INDEX IF NOT EXISTS ix_emails_message_id ON emails(message_id);
        CREATE TABLE IF NOT EXISTS sent_checked (message_id TEXT PRIMARY KEY);
        CREATE TABLE IF NOT EXISTS sent_messages (id INTEGER PRIMARY KEY AUTOINCREMENT, account TEXT NOT NULL, message_id TEXT NOT NULL UNIQUE,
            date TEXT NOT NULL, refs TEXT NOT NULL, recipients TEXT NOT NULL, subject_norm TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS mail_rules (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
        """;

    /// <summary>MailNotices.cs, before the move.</summary>
    public const string MailNotices = """
        CREATE TABLE IF NOT EXISTS mail_notices (
            message_id TEXT PRIMARY KEY, account TEXT NOT NULL, received TEXT NOT NULL, sender TEXT NOT NULL, domain TEXT NOT NULL,
            subject TEXT NOT NULL, kind TEXT NOT NULL, service TEXT NOT NULL, amount TEXT NOT NULL, date TEXT,
            action_needed INTEGER NOT NULL, summary TEXT NOT NULL, thread_id TEXT NOT NULL, read_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_mail_notices_received ON mail_notices(received);
        ALTER TABLE mail_notices ADD COLUMN payee TEXT NOT NULL DEFAULT '';
        ALTER TABLE mail_notices ADD COLUMN version INTEGER NOT NULL DEFAULT 1;
        """;

    /// <summary>
    /// Loops.cs, Corrections.cs, LoopMerge.cs and LoopLinks.cs, before the move: the loops (as first made, then each column
    /// added), the source texts, the labels and what they were compared by, the re-checks, the merges and the links; and the
    /// waiting-on table from before loops, renamed once it was moved in.
    /// </summary>
    public const string Loops = """
        CREATE TABLE "waiting_migrated" (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            kind TEXT NOT NULL, account TEXT NOT NULL, person TEXT NOT NULL, address TEXT, what TEXT NOT NULL, due TEXT,
            created TEXT NOT NULL, message_id TEXT, thread_id TEXT, subject_norm TEXT, subject TEXT,
            status TEXT NOT NULL DEFAULT 'open', resolved_at TEXT,
            sent_uid INTEGER, sent_validity INTEGER, labeled INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS loops (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            direction TEXT NOT NULL, source TEXT NOT NULL, account TEXT NOT NULL DEFAULT '',
            person TEXT NOT NULL, address TEXT, what TEXT NOT NULL, due TEXT, created TEXT NOT NULL,
            source_ref TEXT, thread_id TEXT, subject_norm TEXT, context TEXT,
            status TEXT NOT NULL DEFAULT 'open', resolved_at TEXT,
            sent_uid INTEGER, sent_validity INTEGER, labeled INTEGER NOT NULL DEFAULT 0
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_loops_source ON loops(source, source_ref, direction, what) WHERE source_ref IS NOT NULL AND source_ref <> '';
        CREATE INDEX IF NOT EXISTS ix_loops_status ON loops(status, direction);
        ALTER TABLE loops ADD COLUMN quote TEXT;
        ALTER TABLE loops ADD COLUMN quote_checked INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE loops ADD COLUMN snoozed_until TEXT;
        ALTER TABLE loops ADD COLUMN closed_by TEXT;
        ALTER TABLE loops ADD COLUMN close_reason TEXT;
        ALTER TABLE loops ADD COLUMN close_note TEXT;
        ALTER TABLE loops ADD COLUMN reviewed INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE loops ADD COLUMN merged_into INTEGER;
        ALTER TABLE loops ADD COLUMN edited INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE loops ADD COLUMN deadline TEXT;
        ALTER TABLE loops ADD COLUMN dates_set INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE loops ADD COLUMN quote_version INTEGER NOT NULL DEFAULT 1;
        CREATE TABLE IF NOT EXISTS loop_sources (source_ref TEXT PRIMARY KEY, text TEXT NOT NULL, created TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS loop_labels (
            loop_id INTEGER PRIMARY KEY, verdict TEXT NOT NULL, reason TEXT NOT NULL, created TEXT NOT NULL,
            applied INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS loop_rechecks (loop_id INTEGER PRIMARY KEY, example TEXT NOT NULL, asked TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS loop_evidence (
            loop_id INTEGER PRIMARY KEY, evidence TEXT NOT NULL, item TEXT NOT NULL, quote_done INTEGER NOT NULL DEFAULT 0,
            embedding BLOB, updated TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS loop_merges (a INTEGER NOT NULL, b INTEGER NOT NULL, same INTEGER NOT NULL, decided TEXT NOT NULL,
            PRIMARY KEY (a, b));
        CREATE TABLE IF NOT EXISTS loop_merge_checked (id INTEGER PRIMARY KEY);
        ALTER TABLE loop_merges ADD COLUMN version INTEGER NOT NULL DEFAULT 1;
        ALTER TABLE loop_merges ADD COLUMN by TEXT NOT NULL DEFAULT 'model';
        ALTER TABLE loop_merge_checked ADD COLUMN version INTEGER NOT NULL DEFAULT 1;
        CREATE TABLE IF NOT EXISTS loop_links (loop_id INTEGER NOT NULL, gid TEXT NOT NULL, same INTEGER NOT NULL, decided TEXT NOT NULL,
            version INTEGER NOT NULL, PRIMARY KEY (loop_id, gid));
        """;

    /// <summary>
    /// Packages.cs and CarrierTracking.cs, before the move: the packages (as first made, then the shipping address added), their
    /// history, the emails read, the build, what the user did, the scanned mail and the carrier checks.
    /// </summary>
    public const string Packages = """
        CREATE TABLE IF NOT EXISTS packages (
            id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL UNIQUE, carrier TEXT NOT NULL, tracking TEXT NOT NULL, store TEXT NOT NULL,
            items TEXT NOT NULL, order_ref TEXT NOT NULL, status TEXT NOT NULL, expected TEXT, location TEXT NOT NULL, signature INTEGER NOT NULL,
            held_since TEXT, pickup_by TEXT, delivered_at TEXT, to_po_box INTEGER NOT NULL, state TEXT NOT NULL, created TEXT NOT NULL,
            updated TEXT NOT NULL, status_at TEXT NOT NULL, detail TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_packages_tracking ON packages(tracking);
        CREATE TABLE IF NOT EXISTS package_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT, package_id INTEGER NOT NULL, at TEXT NOT NULL, status TEXT NOT NULL, detail TEXT NOT NULL,
            source TEXT NOT NULL, message_id TEXT
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_package_events ON package_events(package_id, status, at, source);
        CREATE TABLE IF NOT EXISTS package_reads (message_id TEXT PRIMARY KEY, version INTEGER NOT NULL, kind TEXT NOT NULL, read_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS package_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS package_decisions (
            id INTEGER PRIMARY KEY AUTOINCREMENT, tracking TEXT NOT NULL, order_ref TEXT NOT NULL, store TEXT NOT NULL, items TEXT NOT NULL,
            state TEXT NOT NULL, at TEXT NOT NULL, applied INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS mail_pieces (
            id INTEGER PRIMARY KEY AUTOINCREMENT, message_id TEXT NOT NULL, day TEXT NOT NULL, idx INTEGER NOT NULL, sender TEXT NOT NULL,
            kind TEXT NOT NULL, important INTEGER NOT NULL, summary TEXT NOT NULL, UNIQUE(message_id, idx)
        );
        ALTER TABLE packages ADD COLUMN ship_to TEXT NOT NULL DEFAULT '';
        CREATE TABLE IF NOT EXISTS carrier_checks (package_id INTEGER PRIMARY KEY, at TEXT NOT NULL, hash TEXT);
        """;

    /// <summary>MonarchData.cs, before the move: what a sync left (the accounts as first made, then their rate added), and where it was up to.</summary>
    public const string Monarch = """
        CREATE TABLE IF NOT EXISTS monarch_accounts (id TEXT PRIMARY KEY, name TEXT NOT NULL, type TEXT NOT NULL, institution TEXT NOT NULL,
            balance REAL NOT NULL, owner TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS monarch_recurring (id TEXT PRIMARY KEY, kind TEXT NOT NULL, name TEXT NOT NULL, merchant TEXT NOT NULL,
            frequency TEXT NOT NULL, next TEXT, last_paid TEXT, account TEXT NOT NULL, category TEXT NOT NULL, amount REAL NOT NULL, status TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS monarch_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS monarch_transactions (id TEXT PRIMARY KEY, date TEXT NOT NULL, merchant TEXT NOT NULL, merchant_id TEXT NOT NULL,
            amount REAL NOT NULL, category TEXT NOT NULL, account TEXT NOT NULL, pending INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_monarch_transactions_date ON monarch_transactions(date);
        CREATE TABLE IF NOT EXISTS monarch_budget (month TEXT NOT NULL, category TEXT NOT NULL, grp TEXT NOT NULL, type TEXT NOT NULL,
            budget REAL NOT NULL, actual REAL NOT NULL, variability TEXT NOT NULL);
        ALTER TABLE monarch_accounts ADD COLUMN apr REAL;
        """;

    /// <summary>People.cs, before the move: the notes (when a coming thing happens and the rules' version added later), how far
    /// each one's messages were read, and what they usually need.</summary>
    public const string People = """
        CREATE TABLE IF NOT EXISTS people_notes (
            id INTEGER PRIMARY KEY AUTOINCREMENT, person TEXT NOT NULL, kind TEXT NOT NULL, topic TEXT NOT NULL, text TEXT NOT NULL,
            why TEXT NOT NULL DEFAULT '', ask TEXT, until TEXT, status TEXT NOT NULL, source TEXT NOT NULL, created TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_people_notes_person ON people_notes(person COLLATE NOCASE);
        CREATE TABLE IF NOT EXISTS people_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS people_needs (
            id INTEGER PRIMARY KEY AUTOINCREMENT, person TEXT NOT NULL, need TEXT NOT NULL, times INTEGER NOT NULL, last TEXT NOT NULL,
            before TEXT, lead_days INTEGER, every_days INTEGER, loop_ids TEXT NOT NULL, status TEXT NOT NULL, updated TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_people_needs_person ON people_needs(person COLLATE NOCASE);
        ALTER TABLE people_notes ADD COLUMN happens TEXT;
        ALTER TABLE people_notes ADD COLUMN version INTEGER NOT NULL DEFAULT 1;
        """;

    /// <summary>Contacts.cs, before the move: the phone's contacts and the directory Delta sent, each card JSON.</summary>
    public const string Contacts = """
        CREATE TABLE IF NOT EXISTS people (resource_name TEXT PRIMARY KEY, card TEXT NOT NULL, is_me INTEGER NOT NULL DEFAULT 0, synced TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS directory (resource_name TEXT PRIMARY KEY, card TEXT NOT NULL, synced TEXT NOT NULL);
        """;

    /// <summary>Captures.cs, before the move: what the user saved, and its passages for search.</summary>
    public const string Captures = """
        CREATE TABLE IF NOT EXISTS captures (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            kind TEXT NOT NULL, kind_set INTEGER NOT NULL DEFAULT 0,
            title TEXT NOT NULL DEFAULT '', title_set INTEGER NOT NULL DEFAULT 0,
            source TEXT NOT NULL DEFAULT '', created TEXT NOT NULL, at TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending', progress TEXT, error TEXT,
            text TEXT NOT NULL DEFAULT '', transcript INTEGER NOT NULL DEFAULT 0,
            summary TEXT NOT NULL DEFAULT '', decisions TEXT NOT NULL DEFAULT '[]', questions TEXT NOT NULL DEFAULT '[]',
            people TEXT NOT NULL DEFAULT '[]', speakers TEXT NOT NULL DEFAULT '[]', me TEXT,
            event_title TEXT, event_start TEXT, event_set INTEGER NOT NULL DEFAULT 0,
            file TEXT, file_name TEXT, media_type TEXT, file_size INTEGER NOT NULL DEFAULT 0,
            note TEXT, hash TEXT, duration REAL, read_at TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_captures_at ON captures(at);
        CREATE INDEX IF NOT EXISTS ix_captures_status ON captures(status);
        CREATE TABLE IF NOT EXISTS capture_passages (
            capture_id INTEGER NOT NULL, idx INTEGER NOT NULL, speakers TEXT NOT NULL DEFAULT '', start REAL,
            text TEXT NOT NULL, embedding BLOB,
            PRIMARY KEY (capture_id, idx)
        );
        """;

    /// <summary>Shopping.cs and Errands.cs, before the move: the list and its history, buy-again ideas said not now to, whether
    /// the history from Home Assistant's list was read, and the kinds of store an errand can be done at.</summary>
    public const string Shopping = """
        CREATE TABLE IF NOT EXISTS shopping_items (
            id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, key TEXT NOT NULL, quantity TEXT NOT NULL DEFAULT '',
            note TEXT NOT NULL DEFAULT '', store TEXT NOT NULL DEFAULT '', added TEXT NOT NULL, source TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'open', done_at TEXT, ref TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_shopping_status ON shopping_items(status, key);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_shopping_ref ON shopping_items(ref) WHERE ref IS NOT NULL;
        CREATE TABLE IF NOT EXISTS shopping_dismissed (key TEXT PRIMARY KEY, until TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS shopping_meta (name TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS errand_kinds (key TEXT PRIMARY KEY, kinds TEXT NOT NULL, created TEXT NOT NULL);
        """;

    /// <summary>Store.cs, before the move: the log of every exchange and the day's token usage.</summary>
    public const string Store = """
        CREATE TABLE IF NOT EXISTS episodes (
            id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, source TEXT, conversation TEXT, question TEXT NOT NULL, answer TEXT,
            tools TEXT, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, elapsed_ms INTEGER
        );
        CREATE TABLE IF NOT EXISTS usage (
            day TEXT PRIMARY KEY, requests INTEGER NOT NULL DEFAULT 0, input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0, cache_read_tokens INTEGER NOT NULL DEFAULT 0, cache_write_tokens INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS usage_kind (
            day TEXT NOT NULL, kind TEXT NOT NULL, requests INTEGER NOT NULL DEFAULT 0, input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0, cache_read_tokens INTEGER NOT NULL DEFAULT 0, cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (day, kind)
        );
        CREATE TABLE IF NOT EXISTS usage_job (
            day TEXT NOT NULL, job TEXT NOT NULL, model TEXT NOT NULL, requests INTEGER NOT NULL DEFAULT 0, input_tokens INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0, cache_read_tokens INTEGER NOT NULL DEFAULT 0, cache_write_tokens INTEGER NOT NULL DEFAULT 0,
            elapsed_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (day, job, model)
        );
        """;

    /// <summary>Outbox.cs and Feedback.cs, before the move: the notifications (lead, items, subject and buttons added later) and the
    /// outcome log.</summary>
    public const string Outbox = """
        CREATE TABLE IF NOT EXISTS outbox (
            id INTEGER PRIMARY KEY AUTOINCREMENT, created TEXT NOT NULL, kind TEXT NOT NULL,
            title TEXT NOT NULL, message TEXT NOT NULL, tag TEXT NOT NULL DEFAULT '',
            lead TEXT NOT NULL DEFAULT '', items TEXT NOT NULL DEFAULT '', subject TEXT NOT NULL DEFAULT '', actions TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE IF NOT EXISTS feedback (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            ts TEXT NOT NULL, kind TEXT NOT NULL, subject TEXT NOT NULL, signal TEXT NOT NULL, detail TEXT, via TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_feedback_kind ON feedback(kind, subject);
        CREATE INDEX IF NOT EXISTS ix_feedback_ts ON feedback(ts);
        """;

    /// <summary>Activity.cs, before the move: the activity log.</summary>
    public const string Activity = """
        CREATE TABLE IF NOT EXISTS activity (
            id INTEGER PRIMARY KEY AUTOINCREMENT, stream TEXT NOT NULL, entity TEXT NOT NULL, kind TEXT NOT NULL, time TEXT NOT NULL,
            value REAL, due TEXT, ref TEXT NOT NULL, label TEXT NOT NULL DEFAULT ''
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_activity_ref ON activity(stream, ref);
        """;

    /// <summary>Suggestions.cs, before the move: what Delta proposed to learn, the lessons kept, the reflection's runs.</summary>
    public const string Suggestions = """
        CREATE TABLE IF NOT EXISTS suggestions (
            id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, text TEXT NOT NULL, why TEXT NOT NULL DEFAULT '',
            source TEXT NOT NULL DEFAULT '', confidence TEXT NOT NULL DEFAULT 'medium', created TEXT NOT NULL,
            status TEXT NOT NULL DEFAULT 'pending', decided TEXT, result_id INTEGER, embedding BLOB, setting TEXT, value TEXT
        );
        CREATE TABLE IF NOT EXISTS lessons (
            id INTEGER PRIMARY KEY AUTOINCREMENT, text TEXT NOT NULL, created TEXT NOT NULL, source TEXT NOT NULL DEFAULT 'user'
        );
        CREATE TABLE IF NOT EXISTS reflection_runs (
            id INTEGER PRIMARY KEY AUTOINCREMENT, time TEXT NOT NULL, since TEXT NOT NULL, proposed INTEGER NOT NULL,
            duplicates INTEGER NOT NULL, note TEXT NOT NULL DEFAULT ''
        );
        """;

    /// <summary>SpecialistNotes.cs, before the move, from before the user's own words were kept (no <c>said</c>).</summary>
    public const string SpecialistNotes = """
        CREATE TABLE IF NOT EXISTS specialist_notes (id INTEGER PRIMARY KEY AUTOINCREMENT, specialist TEXT NOT NULL, note TEXT NOT NULL,
            about_key TEXT, about_title TEXT, created TEXT NOT NULL);
        """;

    /// <summary>ThreadStore.cs and MemoryIndex.cs, before the move: the conversations, the "About you" facts, questions, and memory retrieval.</summary>
    public const string Thread = """
        CREATE TABLE IF NOT EXISTS topics (
            id INTEGER PRIMARY KEY AUTOINCREMENT, started TEXT NOT NULL, ended TEXT, title TEXT, summary TEXT, facts TEXT, open_items TEXT,
            packaged INTEGER NOT NULL DEFAULT 0, embedding BLOB, category TEXT, conversation TEXT NOT NULL DEFAULT 'main', label TEXT
        );
        CREATE TABLE IF NOT EXISTS messages (
            id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, topic_id INTEGER NOT NULL REFERENCES topics(id), role TEXT NOT NULL,
            text TEXT NOT NULL, tools TEXT NOT NULL DEFAULT '', source TEXT NOT NULL DEFAULT '', cards TEXT, label TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_messages_topic ON messages(topic_id, id);
        CREATE VIRTUAL TABLE IF NOT EXISTS topic_search USING fts5(title, summary, facts, open_items, tokenize = 'porter');
        CREATE TABLE IF NOT EXISTS profile_facts (
            id INTEGER PRIMARY KEY AUTOINCREMENT, text TEXT NOT NULL, created TEXT NOT NULL, source TEXT NOT NULL DEFAULT '',
            pinned INTEGER NOT NULL DEFAULT 0, embedding BLOB, label TEXT
        );
        CREATE TABLE IF NOT EXISTS side_messages (
            id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, thread TEXT NOT NULL, role TEXT NOT NULL, text TEXT NOT NULL,
            tools TEXT NOT NULL DEFAULT '', cards TEXT, label TEXT
        );
        CREATE TABLE IF NOT EXISTS turns (
            id INTEGER PRIMARY KEY AUTOINCREMENT, created TEXT NOT NULL, conversation TEXT NOT NULL, source TEXT NOT NULL, text TEXT NOT NULL,
            status TEXT NOT NULL, client_key TEXT UNIQUE, side INTEGER NOT NULL DEFAULT 0, message_id INTEGER, topic_id INTEGER, error TEXT,
            ended TEXT, person TEXT NOT NULL DEFAULT 'owner', label TEXT
        );
        CREATE TABLE IF NOT EXISTS retrieval_log (at TEXT NOT NULL, phase TEXT NOT NULL, kind TEXT NOT NULL, item_id INTEGER NOT NULL,
            score REAL NOT NULL, included INTEGER NOT NULL, question TEXT NOT NULL DEFAULT '');
        CREATE TABLE IF NOT EXISTS memory_judged (at TEXT NOT NULL, kind TEXT NOT NULL, item_id INTEGER NOT NULL, relevant INTEGER NOT NULL,
            PRIMARY KEY (at, kind, item_id));
        """;

    /// <summary>Tuning.cs, before the move: every change to a tunable setting, and every measurement.</summary>
    public const string Tuning = """
        CREATE TABLE IF NOT EXISTS tuning_changes (
            id INTEGER PRIMARY KEY AUTOINCREMENT, key TEXT NOT NULL, value TEXT NOT NULL, previous TEXT NOT NULL, at TEXT NOT NULL,
            by TEXT NOT NULL, action TEXT NOT NULL, why TEXT NOT NULL DEFAULT '', suggestion_id INTEGER
        );
        CREATE TABLE IF NOT EXISTS tuning_trials (
            id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, key TEXT NOT NULL, candidate TEXT NOT NULL,
            outcome TEXT NOT NULL, detail TEXT NOT NULL, labels INTEGER NOT NULL DEFAULT 0
        );
        """;

    /// <summary>Patterns.cs, before the move: the patterns found in the activity log (the user's verdict added later).</summary>
    public const string Patterns = """
        CREATE TABLE IF NOT EXISTS patterns (
            key TEXT PRIMARY KEY, stream TEXT NOT NULL, entity TEXT NOT NULL, kind TEXT NOT NULL, type TEXT NOT NULL, text TEXT NOT NULL,
            confidence REAL NOT NULL, support INTEGER NOT NULL, last TEXT NOT NULL, next TEXT, params TEXT NOT NULL, updated TEXT NOT NULL,
            active INTEGER NOT NULL DEFAULT 1, hidden INTEGER NOT NULL DEFAULT 0, verdict TEXT
        );
        """;

    /// <summary>Texts.cs, before the move: the texts (thread, time and number added later), how to open each thread, and the
    /// rules open text loops were checked under.</summary>
    public const string Texts = """
        CREATE TABLE IF NOT EXISTS texts (
            id INTEGER PRIMARY KEY AUTOINCREMENT, app TEXT NOT NULL, conversation TEXT NOT NULL, is_group INTEGER NOT NULL,
            sender TEXT NOT NULL, from_me INTEGER NOT NULL, body TEXT NOT NULL, time TEXT NOT NULL, kind TEXT NOT NULL,
            hash TEXT NOT NULL UNIQUE, processed INTEGER NOT NULL DEFAULT 0, received TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS texts_conv ON texts (conversation, time);
        CREATE INDEX IF NOT EXISTS texts_unprocessed ON texts (processed);
        ALTER TABLE texts ADD COLUMN thread_key TEXT;
        ALTER TABLE texts ADD COLUMN ts INTEGER;
        ALTER TABLE texts ADD COLUMN address TEXT;
        CREATE INDEX IF NOT EXISTS texts_thread ON texts (thread_key, ts);
        CREATE TABLE IF NOT EXISTS text_refs (thread_key TEXT NOT NULL, app TEXT NOT NULL, ref TEXT NOT NULL, updated TEXT NOT NULL,
            PRIMARY KEY (thread_key, app));
        CREATE TABLE IF NOT EXISTS text_state (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        """;

    /// <summary>Devices, pairing codes, the account and what encryption relays, as Delta kept them before (Delta's own).</summary>
    public const string Devices = """
        CREATE TABLE IF NOT EXISTS devices (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, kind TEXT NOT NULL,
            token_hash TEXT NOT NULL UNIQUE, paired TEXT NOT NULL, last_seen TEXT, paired_by TEXT NOT NULL, revoked TEXT);
        CREATE TABLE IF NOT EXISTS pairing_codes (code_hash TEXT PRIMARY KEY, created TEXT NOT NULL, expires TEXT NOT NULL, created_by TEXT NOT NULL);
        ALTER TABLE pairing_codes ADD COLUMN workspace TEXT;
        ALTER TABLE devices ADD COLUMN person TEXT;
        ALTER TABLE devices ADD COLUMN named TEXT;
        CREATE TABLE IF NOT EXISTS accounts (id INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT NOT NULL UNIQUE COLLATE NOCASE,
            password_hash TEXT NOT NULL, created TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS seal_owner (id INTEGER PRIMARY KEY CHECK (id = 1), owner_pub TEXT NOT NULL, created TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS device_keys (key_id TEXT PRIMARY KEY, device_id INTEGER, name TEXT NOT NULL, agree_pub TEXT NOT NULL,
            sign_pub TEXT NOT NULL, registered TEXT NOT NULL, approval_by TEXT, approval_at TEXT, approval_sig TEXT,
            revocation_by TEXT, revocation_at TEXT, revocation_sig TEXT);
        CREATE INDEX IF NOT EXISTS device_keys_device ON device_keys (device_id);
        CREATE TABLE IF NOT EXISTS workspaces (name TEXT PRIMARY KEY, sign_pub TEXT NOT NULL, approval_by TEXT, approval_at TEXT,
            approval_sig TEXT, added TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS sealed_items (ref TEXT PRIMARY KEY, workspace TEXT NOT NULL, created TEXT NOT NULL, expires TEXT NOT NULL,
            envelope TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS sealed_items_workspace ON sealed_items (workspace);
        CREATE INDEX IF NOT EXISTS sealed_items_expires ON sealed_items (expires);
        """;

    /// <summary>Phone sync's tables, as every process kept them before.</summary>
    public const string Sync = """
        CREATE TABLE IF NOT EXISTS sync_clock (entity TEXT NOT NULL, id INTEGER NOT NULL, field TEXT NOT NULL, modified TEXT NOT NULL,
            PRIMARY KEY (entity, id, field));
        CREATE TABLE IF NOT EXISTS sync_deleted (entity TEXT NOT NULL, id INTEGER NOT NULL, deleted TEXT NOT NULL, PRIMARY KEY (entity, id));
        CREATE TABLE IF NOT EXISTS sync_ops (op_id TEXT PRIMARY KEY, device TEXT NOT NULL, kind TEXT NOT NULL, at TEXT NOT NULL,
            applied TEXT NOT NULL, status TEXT NOT NULL, note TEXT, server_id INTEGER);
        CREATE TABLE IF NOT EXISTS sync_ids (ref TEXT PRIMARY KEY, entity TEXT NOT NULL, server_id INTEGER NOT NULL);
        """;

    /// <summary>Places, the map squares loaded and the location reminders, as Delta kept them before (Delta's own).</summary>
    public const string Places = """
        CREATE TABLE IF NOT EXISTS places (id INTEGER PRIMARY KEY AUTOINCREMENT, osm_id TEXT NOT NULL UNIQUE, name TEXT NOT NULL,
            kind TEXT NOT NULL, lat REAL NOT NULL, lon REAL NOT NULL, radius INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS places_lat ON places (lat);
        CREATE TABLE IF NOT EXISTS place_cells (cell TEXT PRIMARY KEY, fetched TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS place_reminders (id INTEGER PRIMARY KEY AUTOINCREMENT, what TEXT NOT NULL, kinds TEXT NOT NULL,
            store TEXT NOT NULL, from_at TEXT, until_at TEXT NOT NULL, created TEXT NOT NULL, done_at TEXT, done_place TEXT NOT NULL DEFAULT '');
        """;

    /// <summary>Delta speaking first's state, one text by key, and Later (every process's).</summary>
    public const string Proactive = """
        CREATE TABLE IF NOT EXISTS proactive (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS later (subject TEXT PRIMARY KEY, until TEXT NOT NULL, title TEXT NOT NULL, created TEXT NOT NULL);
        """;

    /// <summary>The workspaces' links, what waits for them, and what went wrong (Delta's own).</summary>
    public const string WorkspaceLinks = """
        CREATE TABLE IF NOT EXISTS workspace_links (name TEXT PRIMARY KEY, device_id INTEGER NOT NULL, registered TEXT NOT NULL, last_seen TEXT,
            settings TEXT, settings_by TEXT, settings_at TEXT, settings_sig TEXT, agree_pub TEXT, agree_sig TEXT, match_key_id TEXT);
        CREATE TABLE IF NOT EXISTS workspace_inbound (id TEXT PRIMARY KEY, workspace TEXT NOT NULL, envelope TEXT NOT NULL,
            size INTEGER NOT NULL DEFAULT 0, created TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS workspace_problems (workspace TEXT NOT NULL, kind TEXT NOT NULL, title TEXT NOT NULL, note TEXT,
            since TEXT NOT NULL, PRIMARY KEY (workspace, kind));
        CREATE TABLE IF NOT EXISTS workspace_failures (id TEXT PRIMARY KEY, workspace TEXT NOT NULL, title TEXT NOT NULL, note TEXT,
            at TEXT NOT NULL);
        """;

    /// <summary>The shared picture's tables (<c>picture.db</c>), as PictureStore, WorkspaceCommands and the views made them.</summary>
    public const string Picture = """
        CREATE TABLE IF NOT EXISTS records (id TEXT PRIMARY KEY, owner TEXT NOT NULL, kind TEXT NOT NULL, hash TEXT NOT NULL,
            structure TEXT NOT NULL, content TEXT, content_label TEXT NOT NULL DEFAULT '', card TEXT,
            feed TEXT NOT NULL, seq INTEGER NOT NULL, updated TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_records_kind ON records(kind, owner);
        CREATE TABLE IF NOT EXISTS feeds (feed TEXT PRIMARY KEY, last_seq INTEGER NOT NULL, heard TEXT, batch_hash TEXT);
        CREATE TABLE IF NOT EXISTS skipped (feed TEXT NOT NULL, ref TEXT NOT NULL, kind TEXT NOT NULL, why TEXT NOT NULL,
            open INTEGER NOT NULL, at TEXT NOT NULL, PRIMARY KEY (feed, ref));
        CREATE TABLE IF NOT EXISTS picture_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS commands (id TEXT PRIMARY KEY, workspace TEXT NOT NULL, target TEXT NOT NULL, body TEXT NOT NULL,
            created TEXT NOT NULL, done TEXT, ok INTEGER, error TEXT, retry_at TEXT, tries INTEGER NOT NULL DEFAULT 0, done_seq INTEGER);
        CREATE INDEX IF NOT EXISTS ix_commands_waiting ON commands(workspace, done);
        CREATE TABLE IF NOT EXISTS attention_done (id TEXT PRIMARY KEY, at TEXT NOT NULL, how TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS cross_rechecks (gid TEXT PRIMARY KEY, done TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS loop_groups (a TEXT NOT NULL, b TEXT NOT NULL, same INTEGER NOT NULL, decided TEXT NOT NULL,
            version INTEGER NOT NULL, by TEXT NOT NULL, PRIMARY KEY (a, b));
        CREATE TABLE IF NOT EXISTS person_ids (gid TEXT PRIMARY KEY, person TEXT NOT NULL, since TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS person_matches (a TEXT NOT NULL, b TEXT NOT NULL, same INTEGER NOT NULL, at TEXT NOT NULL, PRIMARY KEY (a, b));
        CREATE TABLE IF NOT EXISTS workspace_jobs (key TEXT PRIMARY KEY, workspace TEXT NOT NULL, kind TEXT NOT NULL, line TEXT NOT NULL,
            card TEXT, problem TEXT, at TEXT NOT NULL);
        """;

    /// <summary>The commands a process applied to its own items, in its <c>delta.db</c>.</summary>
    public const string CommandsApplied = """
        CREATE TABLE IF NOT EXISTS commands_applied (id TEXT PRIMARY KEY, target TEXT NOT NULL, verb TEXT NOT NULL, ok INTEGER NOT NULL,
            error TEXT, at TEXT NOT NULL);
        """;

    /// <summary>What a process published (<c>publish.db</c>), as the Publisher and OpaqueIds made it.</summary>
    public const string Publish = """
        CREATE TABLE IF NOT EXISTS published (id TEXT PRIMARY KEY, projector TEXT NOT NULL, hash TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS publish_state (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS publish_pending (ord INTEGER PRIMARY KEY, seq INTEGER NOT NULL, reset INTEGER NOT NULL, projector TEXT,
            record TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS opaque_ids (opaque TEXT PRIMARY KEY, id TEXT NOT NULL);
        """;

    /// <summary>A workspace's link database (<c>workspace.db</c>), as WorkspaceStore made it.</summary>
    public const string Workspace = """
        CREATE TABLE IF NOT EXISTS audit (id INTEGER PRIMARY KEY AUTOINCREMENT, at TEXT NOT NULL, ask_id TEXT NOT NULL, question TEXT NOT NULL,
            for_delta TEXT NOT NULL, outcome TEXT NOT NULL, reasons TEXT, ref TEXT);
        CREATE TABLE IF NOT EXISTS received (ref TEXT PRIMARY KEY, at TEXT NOT NULL, note INTEGER);
        CREATE TABLE IF NOT EXISTS audit_sealed (day TEXT PRIMARY KEY, hash TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS outbox (ask_id TEXT PRIMARY KEY, answer TEXT NOT NULL, created TEXT NOT NULL, attempts INTEGER NOT NULL DEFAULT 0,
            last_error TEXT);
        """;
}
