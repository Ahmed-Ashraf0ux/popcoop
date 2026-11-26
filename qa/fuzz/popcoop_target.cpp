// PopCoop fuzz target: a game-free model of the pure combat authority, actor matching, HP merge, ownership
// epoch and deferred-interaction rules used by the mod. It is a MODEL, not the engine: no Unity, no IL2CPP, no
// sockets. It runs 2 to 4 copies of the rules in one process over the framework's lossy link.
//
// Read qa/fuzz/README.md before changing this file. The README lists what the model covers and what it does
// not cover (engine hooks, real network, real save data).
//
// Protocol (machine 0 is the host):
//   host -> client  Event batch, reliable: Go-back-N by event seq, cumulative Ack. Events carry actor state
//                   snapshots (epoch + per-actor seq), player markers, door state, and full resets.
//   client -> host  Intent batch, reliable: ordered per (client, world epoch). Only player markers, hits and
//                   activations are client-originated.
//   host -> client  Intent Ack (world epoch + contiguous seq).
//   client -> host  Event Ack (contiguous event seq).
//   Anyone -> anyone P_ClientState: illegal actor publication, used only by the Stale op to prove it is rejected.
//
// Actor state updates are authoritative and always originate on the host (origin 0). A client applies an update
// only from the current ownership epoch, only with a newer per-actor seq, and only if it lowers HP or reports
// death. A client never publishes actor state.
#include <algorithm>
#include <deque>
#include <iterator>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <vector>

#include "coopfuzz/fuzz.h"

namespace coopfuzz {
namespace {

// ------------------------------------------------------------------ mutation twins
struct Bugs {
    bool hpOverwrite = false;      // a higher remote HP overwrites the local (lower) value
    bool deathAll = false;         // one remote death kills every actor matched locally
    bool staleAccept = false;      // an older world/ownership epoch is accepted
    bool doubleApply = false;      // a duplicate player intent is applied again
    bool noPositionMatch = false;  // a hit is applied to any actor instead of the nearest within 4 m
};
const char* const kBugNames[] = {"hp_overwrite", "death_all", "stale_accept", "double_apply", "no_position_match"};
bool setBug(Bugs& b, const std::string& n) {
    bool* f[] = {&b.hpOverwrite, &b.deathAll, &b.staleAccept, &b.doubleApply, &b.noPositionMatch};
    for (size_t i = 0; i < sizeof kBugNames / sizeof *kBugNames; ++i)
        if (n == kBugNames[i]) { *f[i] = true; return true; }
    return false;
}

// ------------------------------------------------------------------ bytes and ids
uint32_t fnv32(const uint8_t* p, size_t n) {
    uint32_t h = 2166136261u;
    for (size_t i = 0; i < n; ++i) { h ^= p[i]; h *= 16777619u; }
    return h;
}
struct W {
    Bytes b;
    void u8(uint8_t v) { b.push_back(v); }
    void u32(uint32_t v) { for (int i = 0; i < 4; ++i) b.push_back(static_cast<uint8_t>(v >> (8 * i))); }
    void i32(int32_t v) { u32(static_cast<uint32_t>(v)); }
};
struct R {
    const uint8_t* p;
    size_t n;
    size_t i = 0;
    bool ok = true;
    R(const uint8_t* d, size_t len) : p(d), n(len) {}
    uint8_t u8() { if (i + 1 > n) { ok = false; return 0; } return p[i++]; }
    uint32_t u32() {
        if (i + 4 > n) { ok = false; return 0; }
        uint32_t v = 0;
        for (int k = 0; k < 4; ++k) v |= static_cast<uint32_t>(p[i + static_cast<size_t>(k)]) << (8 * k);
        i += 4;
        return v;
    }
    int32_t i32() { return static_cast<int32_t>(u32()); }
};

// Stable ids. Actors keep their ref across sessions; players use a separate range; the door is one thing.
constexpr uint32_t kPlayerBase = 0x100;
constexpr uint32_t kActorBase = 0x200;
constexpr uint32_t kDoorId = 0x300;
constexpr int kActorCount = 4;
constexpr int kHpFull = 1000;        // HP ratio 0..1, carried as permille so the model is exact
constexpr int kMatchRadiusDm = 40;   // ActorMatcher call in NetSession uses 4 m; positions here are decimetres
constexpr int kAimSpreadDm = 25;     // client aim spread; the 4 m matcher still has to pick the target actor

enum PktType : uint8_t { P_Events = 1, P_EventAck = 2, P_Intents = 3, P_IntentAck = 4, P_ClientState = 5 };
enum EvType : uint8_t { Ev_State = 1, Ev_PlayerPos = 2, Ev_Door = 3, Ev_Reset = 4 };
enum IntentKind : uint8_t { I_Move = 1, I_Hit = 2, I_Activate = 3 };

struct ActorView {
    int x = 0, y = 0;
    int hp = kHpFull;
    bool dead = false;
    uint32_t owner = 0;
    uint32_t epoch = 1;
    uint32_t lastSeq = 0;      // last accepted per-(actor, epoch) seq
    uint32_t lastEvSeq = 0;    // last accepted event seq that touched this actor (orders Reset against state events)
    bool deathApplied = false;
    int authHp = kHpFull;      // last authoritative HP, kept so a prediction can be dropped at a reset
    bool authDead = false;
};
struct PlayerView {
    int x = 0, y = 0;
    uint32_t lastEvSeq = 0;    // last PlayerPos event seq applied for this player
};
struct Intent {
    uint8_t kind = 0;
    int x = 0, y = 0, damage = 0;
};
struct PendingActivate {
    uint64_t idem = 0;
    int client = 0;
    uint32_t seq = 0;
    uint32_t worldEpoch = 0;
};
struct HistState {
    uint32_t ref = 0;
    int x = 0, y = 0, hp = kHpFull;
    bool dead = false;
    uint32_t epoch = 0, worldEpoch = 0, seq = 0;
};
// A state event that arrived before the Reset that supersedes its baseline. It is re-tried after the
// Reset applies, so an out-of-order post-load hit is not lost.
struct PendingState {
    uint32_t eseq = 0, ref = 0;
    int x = 0, y = 0, hp = kHpFull;
    bool dead = false;
    uint32_t epoch = 0, aseq = 0, wepoch = 0;
};
struct SavedWorld {
    bool has = false;
    int hp[kActorCount] = {};
    bool dead[kActorCount] = {};
    bool doorOpen = false;
};

// Apply-log idem space: an 8-bit tag and a 56-bit payload. Tags keep the message kinds apart; the payload
// carries the event sequence (or the intent's client/epoch/seq) that is stable across resends.
constexpr uint64_t kIdemPayloadMask = (1ull << 56) - 1;
uint64_t msgIdem(uint8_t tag, uint64_t payload) { return (static_cast<uint64_t>(tag) << 56) | (payload & kIdemPayloadMask); }
uint64_t intentIdem(int client, uint32_t worldEpoch, uint32_t seq) {
    uint64_t payload = (static_cast<uint64_t>(client & 0xF) << 52) |
                       (static_cast<uint64_t>(worldEpoch & 0xFFFF) << 36) |
                       (static_cast<uint64_t>(seq) & ((1ull << 36) - 1));
    return msgIdem(7, payload);
}

class PopCoopTarget : public TargetBase {
public:
    PopCoopTarget(const Scenario& s, const Bugs& b) : bugs_(b), net_(s.machines, s.seed * 131 + 17), n_(s.machines) {
        LinkParams link = s.link;
        if (!s.profile.empty()) { linkProfile(s.profile, link); profileOwnsLink_ = true; }
        net_.setLink(link);
        mach_.resize(static_cast<size_t>(n_));
        for (int m = 0; m < n_; ++m) {
            Mach& M = mach_[static_cast<size_t>(m)];
            M.id = m;
            for (int p = 0; p < n_; ++p) { PlayerView pv; pv.x = 100 + p * 50; pv.y = 100; M.players[p] = pv; }
            for (int i = 0; i < kActorCount; ++i) {
                ActorView a;
                a.x = 100 + i * 150;
                a.y = 400;
                a.hp = kHpFull;
                a.owner = 0;
                a.epoch = 1;
                M.actors[kActorBase + static_cast<uint32_t>(i)] = a;
            }
        }
        // The host owns every AI actor. One grant per actor, one epoch that will never go down.
        for (int i = 0; i < kActorCount; ++i) logOwn(OwnEvent::Grant, static_cast<int>(kActorBase + static_cast<uint32_t>(i)), 0, -1, 1);
        counters_["own_grants"] += static_cast<uint64_t>(kActorCount);
        transition_ = true;      // initial world settle: Activate intents queue until it is over
        transitionAt_ = 150;
    }

    // ------------------------------------------------------------ ITarget
    uint64_t now() const override { return now_; }
    int machines() const override { return n_; }
    bool connected(int m) const override { return m >= 0 && m < n_; }
    uint64_t repairs(int) const override { return 0; }   // the model has no digest repair path; the event stream retransmits

    std::map<std::string, uint64_t> stats() const override {
        std::map<std::string, uint64_t> s = counters_;
        s["net_sent"] = net_.stats().sent;
        s["net_lost"] = net_.stats().lost;
        s["net_dup"] = net_.stats().duplicated;
        s["net_corrupt"] = net_.stats().corrupted;
        s["apply_events"] = apply_.size();
        s["own_events"] = own_.size();
        return s;
    }

    std::vector<Thing> view(int m) const override {
        std::vector<Thing> v;
        const Mach& M = mach_[static_cast<size_t>(m)];
        for (int p = 0; p < n_; ++p) {
            Thing t;
            t.netId = kPlayerBase + static_cast<uint32_t>(p);
            t.type = 0;
            t.hp = 100;
            t.owner = -1;
            t.epoch = 0;
            auto it = M.players.find(p);
            if (it != M.players.end()) { t.x = it->second.x; t.y = it->second.y; }
            v.push_back(t);
        }
        for (auto& kv : M.actors) {
            Thing t;
            t.netId = kv.first;
            t.type = 1;
            t.ident = kv.first;          // the actor ref is its stable identity
            t.x = kv.second.x;
            t.y = kv.second.y;
            t.cell = 0;
            t.hp = kv.second.hp;
            t.dead = kv.second.dead;
            t.owner = static_cast<int>(kv.second.owner);
            t.epoch = kv.second.epoch;
            v.push_back(t);
        }
        Thing d;
        d.netId = kDoorId;
        d.type = 3;
        d.open = M.doorOpen;
        d.owner = -1;
        d.epoch = 0;
        v.push_back(d);
        std::sort(v.begin(), v.end(), [](const Thing& a, const Thing& b) { return a.netId < b.netId; });
        return v;
    }

    uint64_t digest(int m, int cat) const override {
        uint64_t h = 1469598103934665603ull ^ static_cast<uint64_t>(cat);
        auto mix = [&h](uint64_t v) { h ^= v + 0x9E3779B97F4A7C15ull + (h << 6) + (h >> 2); h *= 1099511628211ull; };
        const Mach& M = mach_[static_cast<size_t>(m)];
        if (cat == 3) mix(M.worldEpoch);
        for (auto& t : view(m)) {
            int need = cat == 0 ? 0 : cat == 1 ? 1 : cat == 2 ? 3 : -1;
            if (need >= 0 && static_cast<int>(t.type) != need) continue;
            mix(t.netId); mix(t.type); mix(t.ident); mix(static_cast<uint64_t>(t.x)); mix(static_cast<uint64_t>(t.y));
            mix(static_cast<uint64_t>(t.cell)); mix(static_cast<uint64_t>(t.hp)); mix(t.dead ? 1u : 0u);
            mix(static_cast<uint64_t>(t.owner + 1)); mix(t.epoch); mix(static_cast<uint64_t>(t.holder + 1)); mix(t.open ? 1u : 0u);
        }
        return h;
    }

    bool quiescent() const override {
        if (!frozen_ || !net_.idle() || transition_ || !deferred_.empty()) return false;
        for (int c = 1; c < n_; ++c) {
            const Mach& M = mach_[static_cast<size_t>(c)];
            auto ackIt = eventAck_.find(c);
            uint32_t ack = ackIt == eventAck_.end() ? 0 : ackIt->second;
            if (ack != evLog_.size() || M.evAck != evLog_.size()) return false;
            auto nextIt = nextIntent_.find(c);
            uint32_t next = nextIt == nextIntent_.end() ? 1 : nextIt->second;
            if (next != M.intents.size() + 1 || M.intentAcked != M.intents.size()) return false;
            auto bufIt = bufferedIntent_.find(c);
            if (bufIt != bufferedIntent_.end() && !bufIt->second.empty()) return false;
        }
        return true;
    }

    void heal() override {
        frozen_ = true;
        net_.setLink(LinkParams());
        for (int m = 0; m < n_; ++m) net_.setConnected(m, true);
        // One last stale packet that was already on the wire when the session went quiet. The reliable event
        // stream delivers it after every real update, which is the only way the final state can show a heal.
        appendLateReplays();
    }

    void advance(uint64_t toMs) override {
        while (now_ < toMs) {
            now_ = std::min<uint64_t>(now_ + 10, toMs);
            net_.advance(now_);
            pollAll();
            while (now_ >= nextPump_) { nextPump_ += 50; pump(); }
            if (transition_ && now_ >= transitionAt_) drainDeferred();
        }
    }

    void apply(const Op& op) override {
        ++counters_[std::string("op_") + opName(op.kind)];
        int m = op.m;
        if (m < 0 || m >= n_) m = 0;
        switch (op.kind) {
            case OpKind::Move: doMove(m, op.a, op.b); return;
            case OpKind::Hit: doHit(m, op.a, op.b); return;
            case OpKind::Activate: doActivate(m); return;
            case OpKind::Save: doSave(m); return;
            case OpKind::Load: doLoad(m); return;
            case OpKind::SetLink: doSetLink(op); return;
            case OpKind::Stale: doStale(op); return;
            case OpKind::Join:
            case OpKind::Leave:
            case OpKind::Pickup:
            case OpKind::Drop:
            case OpKind::Spawn:
                counters_["op_ignored_out_of_scope"]++;
                return;
            default: return;
        }
    }

private:
    struct Mach {
        int id = 0;
        uint32_t worldEpoch = 0;
        std::map<uint32_t, ActorView> actors;
        std::map<int, PlayerView> players;
        bool doorOpen = false;
        uint32_t doorEvSeq = 0;
        std::set<uint32_t> evSeen;
        uint32_t evAck = 0;
        std::vector<Bytes> intents;      // seq = index + 1 inside the current world epoch
        uint32_t intentAcked = 0;
        std::deque<Bytes> ring[4];       // recently sent raw packets, for the Stale op
        std::deque<Intent> hitHist;      // recent hit intents, for the stale-hit replay
        std::deque<PendingState> pendingStates;   // rejected state events, retried after a Reset
    };

    static int clampi(int v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : v; }

    // ------------------------------------------------------------ transport
    void sendPacket(int from, int to, uint8_t type, const Bytes& body, bool record = true) {
        Bytes raw;
        raw.push_back(type);
        raw.insert(raw.end(), body.begin(), body.end());
        uint32_t h = fnv32(raw.data(), raw.size());
        for (int i = 0; i < 4; ++i) raw.push_back(static_cast<uint8_t>(h >> (8 * i)));
        auto& ring = mach_[static_cast<size_t>(from)].ring[to];
        if (record) {
            ring.push_back(raw);
            while (ring.size() > 32) ring.pop_front();
        }
        net_.send(from, to, raw);
    }
    void pollAll() {
        for (int m = 0; m < n_; ++m) {
            int from = 0;
            Bytes d;
            while (net_.poll(m, from, d)) handle(m, from, d);
        }
    }
    void handle(int m, int from, const Bytes& d) {
        if (d.size() < 5) { ++counters_["bad_packet"]; return; }
        uint32_t want = fnv32(d.data(), d.size() - 4);
        R tail(d.data() + d.size() - 4, 4);
        if (tail.u32() != want) { ++counters_["corrupt_dropped"]; return; }
        R r(d.data() + 1, d.size() - 5);
        switch (d[0]) {
            case P_Events: if (m != 0 && from == 0) onEventBatch(m, r); break;
            case P_EventAck: if (m == 0 && r.ok) eventAck_[from] = std::max(eventAck_[from], r.u32()); break;
            case P_Intents: if (m == 0) onIntentBatch(from, r); break;
            case P_IntentAck:
                if (m != 0 && r.ok) {
                    uint32_t epoch = r.u32();
                    uint32_t ack = r.u32();
                    Mach& M = mach_[static_cast<size_t>(m)];
                    if (r.ok && epoch == M.worldEpoch) M.intentAcked = std::max(M.intentAcked, std::min<uint32_t>(ack, static_cast<uint32_t>(M.intents.size())));
                }
                break;
            case P_ClientState: onClientState(m, from, r); break;
            default: ++counters_["unknown_packet"]; break;
        }
    }

    // ------------------------------------------------------------ pumping
    void pump() {
        if (n_ < 2) return;
        for (int c = 1; c < n_; ++c) {
            // Host -> client events: send new ones ahead, and resend unacked ones. This is a deliberate window, so
            // loss and jitter can deliver events out of order and the epoch/seq checks are reachable.
            uint32_t ack = eventAck_[c];
            uint32_t total = static_cast<uint32_t>(evLog_.size());
            uint32_t from = ack;
            uint32_t cnt = std::min<uint32_t>(16, total - std::min(from, total));
            if (cnt > 0) sendEventBatch(c, from, cnt);
            uint32_t& sent = eventSentTo_[c];
            if (sent < total) {
                uint32_t ahead = std::min<uint32_t>(16, total - sent);
                if (ahead > 0 && sent + 1 != from) sendEventBatch(c, sent, ahead);
                sent += ahead;
            }
            // Client -> host intents: resend from the contiguous ack; the host buffers gaps.
            Mach& M = mach_[static_cast<size_t>(c)];
            uint32_t iack = std::min<uint32_t>(M.intentAcked, static_cast<uint32_t>(M.intents.size()));
            uint32_t icnt = std::min<uint32_t>(16, static_cast<uint32_t>(M.intents.size()) - iack);
            if (icnt > 0) sendIntentBatch(c, iack, icnt);
        }
    }
    void sendEventBatch(int c, uint32_t from, uint32_t cnt) {
        W w;
        w.u32(cnt);
        for (uint32_t i = 0; i < cnt; ++i) {
            const Bytes& e = evLog_[from + i];
            w.u32(from + i + 1);
            w.u32(static_cast<uint32_t>(e.size()));
            w.b.insert(w.b.end(), e.begin(), e.end());
        }
        sendPacket(0, c, P_Events, w.b);
        counters_["event_batches_sent"]++;
    }
    void sendIntentBatch(int c, uint32_t from, uint32_t cnt) {
        Mach& M = mach_[static_cast<size_t>(c)];
        W w;
        w.u32(M.worldEpoch);
        w.u32(cnt);
        for (uint32_t i = 0; i < cnt; ++i) {
            const Bytes& in = M.intents[from + i];
            w.u32(from + i + 1);
            w.u32(static_cast<uint32_t>(in.size()));
            w.b.insert(w.b.end(), in.begin(), in.end());
        }
        sendPacket(c, 0, P_Intents, w.b);
        counters_["intent_batches_sent"]++;
    }

    // ------------------------------------------------------------ events
    uint32_t appendEvent(const Bytes& b) {
        evLog_.push_back(b);
        return static_cast<uint32_t>(evLog_.size());
    }
    void emitState(uint32_t ref) {
        Mach& H = mach_[0];
        auto it = H.actors.find(ref);
        if (it == H.actors.end()) return;
        ActorView& a = it->second;
        a.lastSeq = ++pubSeq_[ref];
        Bytes b;
        {
            W w;
            w.u8(Ev_State); w.u32(ref); w.i32(a.x); w.i32(a.y); w.i32(a.hp); w.u8(a.dead ? 1 : 0);
            w.u32(a.epoch); w.u32(a.lastSeq); w.u32(H.worldEpoch);
            b = w.b;
        }
        uint32_t eseq = appendEvent(b);
        a.lastEvSeq = eseq;
        uint64_t idemPos = msgIdem(1, eseq);
        uint64_t idemHp = msgIdem(2, eseq);
        logApply(0, idemPos, static_cast<int>(ref), a.epoch, a.lastSeq, 0, ApplyKind::Pos, true, H.worldEpoch, "");
        logApply(0, idemHp, static_cast<int>(ref), a.epoch, a.lastSeq, 0, ApplyKind::Hp, true, H.worldEpoch, "");
        counters_["state_broadcasts"]++;
        hist_.push_back({ref, a.x, a.y, a.hp, a.dead, a.epoch, H.worldEpoch, a.lastSeq});
        while (hist_.size() > 64) hist_.pop_front();
    }
    void emitPlayerPos(int origin) {
        Mach& H = mach_[0];
        auto it = H.players.find(origin);
        if (it == H.players.end()) return;
        W w;
        w.u8(Ev_PlayerPos); w.u32(static_cast<uint32_t>(origin)); w.i32(it->second.x); w.i32(it->second.y);
        uint32_t eseq = appendEvent(w.b);
        markerEvSeq_[origin] = eseq;
        logApply(0, msgIdem(4, eseq), static_cast<int>(kPlayerBase + static_cast<uint32_t>(origin)), 0, eseq, origin,
                 ApplyKind::PlayerPos, true, H.worldEpoch, "");
        counters_["player_pos_broadcasts"]++;
    }
    void emitDoor() {
        Mach& H = mach_[0];
        W w;
        w.u8(Ev_Door); w.u8(H.doorOpen ? 1 : 0);
        uint32_t eseq = appendEvent(w.b);
        doorEvSeq_ = eseq;
        logApply(0, msgIdem(5, eseq), static_cast<int>(kDoorId), 0, eseq, 0, ApplyKind::Door, true, H.worldEpoch, "");
        counters_["door_broadcasts"]++;
    }
    void emitReset() {
        Mach& H = mach_[0];
        W w;
        w.u8(Ev_Reset); w.u32(H.worldEpoch);
        w.u32(static_cast<uint32_t>(H.actors.size()));
        for (auto& kv : H.actors) {
            const ActorView& a = kv.second;
            w.u32(kv.first); w.i32(a.x); w.i32(a.y); w.i32(a.hp); w.u8(a.dead ? 1 : 0);
            w.u32(a.epoch); w.u32(a.lastSeq); w.u32(a.lastEvSeq);
        }
        w.u32(static_cast<uint32_t>(n_));
        for (int p = 0; p < n_; ++p) {
            auto it = H.players.find(p);
            w.u32(static_cast<uint32_t>(p));
            w.i32(it == H.players.end() ? 0 : it->second.x);
            w.i32(it == H.players.end() ? 0 : it->second.y);
            auto mIt = markerEvSeq_.find(p);
            w.u32(mIt == markerEvSeq_.end() ? 0 : mIt->second);
        }
        w.u8(H.doorOpen ? 1 : 0);
        w.u32(doorEvSeq_);
        uint32_t eseq = appendEvent(w.b);
        logApply(0, msgIdem(3, eseq), -1, 0, 0, 0, ApplyKind::Reset, true, H.worldEpoch, "");
        uint32_t i = 0;
        for (auto& kv : H.actors) {
            logApply(0, msgIdem(6, (static_cast<uint64_t>(eseq) << 4) | i), static_cast<int>(kv.first), kv.second.epoch,
                     kv.second.lastSeq, 0, ApplyKind::Pos, true, H.worldEpoch, "");
            ++i;
        }
        counters_["resets_broadcast"]++;
    }

    // ------------------------------------------------------------ host: intents
    void onIntentBatch(int from, R& r) {
        uint32_t epoch = r.u32();
        uint32_t count = r.u32();
        if (!r.ok || count > 64) { ++counters_["bad_intent_batch"]; return; }
        Mach& H = mach_[0];
        for (uint32_t k = 0; k < count && r.ok; ++k) {
            uint32_t seq = r.u32();
            uint32_t len = r.u32();
            if (!r.ok || r.i + len > r.n) return;
            Bytes item(r.p + r.i, r.p + r.i + len);
            r.i += len;
            Intent in;
            if (!decodeIntent(item, in)) { ++counters_["bad_intent"]; continue; }
            if (epoch != H.worldEpoch) {
                logApply(0, intentIdem(from, epoch, seq), -1, 0, seq, from, ApplyKind::Intent, false, epoch, "stale world epoch");
                continue;
            }
            uint32_t& next = nextIntent_[from];
            if (next == 0) next = 1;
            if (seq < next) {
                if (bugs_.doubleApply) {
                    hostIntent(from, seq, epoch, in);   // the twin: apply a duplicate again
                } else {
                    logApply(0, intentIdem(from, epoch, seq), -1, 0, seq, from, ApplyKind::Intent, false, epoch, "duplicate intent");
                }
                continue;
            }
            if (seq > next) {
                bufferedIntent_[from][seq] = in;
                continue;
            }
            hostIntent(from, seq, epoch, in);
            ++next;
            auto& buf = bufferedIntent_[from];
            while (true) {
                auto it = buf.find(next);
                if (it == buf.end()) break;
                Intent nextIn = it->second;
                buf.erase(it);
                hostIntent(from, next, epoch, nextIn);
                ++next;
            }
        }
        uint32_t& ack = intentAck_[from];
        uint32_t& next = nextIntent_[from];
        if (next == 0) next = 1;
        ack = std::max(ack, next - 1);
        W w;
        w.u32(H.worldEpoch);
        w.u32(ack);
        sendPacket(0, from, P_IntentAck, w.b, false);
        counters_["intent_batches_received"]++;
    }

    void hostIntent(int client, uint32_t seq, uint32_t worldEpoch, const Intent& in) {
        Mach& H = mach_[0];
        uint64_t idem = intentIdem(client, worldEpoch, seq);
        auto accept = [&](int ref, uint32_t epoch) {
            logApply(0, idem, ref, epoch, seq, client, ApplyKind::Intent, true, worldEpoch, "");
        };
        auto reject = [&](const char* why) {
            logApply(0, idem, -1, 0, seq, client, ApplyKind::Intent, false, worldEpoch, why);
        };
        switch (in.kind) {
            case I_Move: {
                if (client < 0 || client >= n_) { reject("not joined"); return; }
                auto it = H.players.find(client);
                if (it == H.players.end()) { reject("no player"); return; }
                it->second.x = clampi(in.x, 0, 1000);
                it->second.y = clampi(in.y, 0, 1000);
                emitPlayerPos(client);
                accept(static_cast<int>(kPlayerBase + static_cast<uint32_t>(client)), 0);
                counters_["moves_applied"]++;
                return;
            }
            case I_Hit: {
                int ref = 0;
                if (!pickMatch(ref, in.x, in.y)) { reject("no match"); counters_["hits_no_match"]++; return; }
                auto it = H.actors.find(static_cast<uint32_t>(ref));
                if (it == H.actors.end()) { reject("gone"); return; }
                ActorView& a = it->second;
                a.hp = std::max(0, a.hp - in.damage);
                if (a.hp == 0 && !a.dead) { a.dead = true; counters_["deaths"]++; }
                emitState(static_cast<uint32_t>(ref));
                accept(ref, a.epoch);
                counters_["hits_applied"]++;
                return;
            }
            case I_Activate: {
                if (transition_) {
                    PendingActivate p;
                    p.idem = idem; p.client = client; p.seq = seq; p.worldEpoch = worldEpoch;
                    deferred_.push_back(p);
                    reject("queued for transition");
                    counters_["activations_queued"]++;
                    return;
                }
                H.doorOpen = !H.doorOpen;
                emitDoor();
                accept(static_cast<int>(kDoorId), 0);
                counters_["activations_applied"]++;
                return;
            }
            default: reject("bad intent"); return;
        }
    }

    void drainDeferred() {
        transition_ = false;
        Mach& H = mach_[0];
        std::deque<PendingActivate> q;
        q.swap(deferred_);
        for (auto& p : q) {
            if (p.worldEpoch != H.worldEpoch) {
                logApply(0, p.idem, -1, 0, p.seq, p.client, ApplyKind::Intent, false, p.worldEpoch, "stale world epoch at settle");
                counters_["activations_dropped"]++;
                continue;
            }
            H.doorOpen = !H.doorOpen;
            emitDoor();
            logApply(0, p.idem, static_cast<int>(kDoorId), 0, p.seq, p.client, ApplyKind::Intent, true, p.worldEpoch, "");
            counters_["activations_deferred_applied"]++;
        }
    }

    bool pickMatch(int& refOut, int x, int y) {
        Mach& H = mach_[0];
        if (bugs_.noPositionMatch) {
            // The twin: ignore the named position and apply to the first actor in the world, dead or alive.
            if (H.actors.empty()) return false;
            refOut = static_cast<int>(H.actors.begin()->first);
            return true;
        }
        int best = -1;
        int64_t bestSq = 0;
        for (auto& kv : H.actors) {
            const ActorView& a = kv.second;
            if (a.dead) continue;
            int dx = a.x - x, dy = a.y - y;
            int64_t sq = static_cast<int64_t>(dx) * dx + static_cast<int64_t>(dy) * dy;
            if (sq > static_cast<int64_t>(kMatchRadiusDm) * kMatchRadiusDm) continue;
            if (best < 0 || sq < bestSq || (sq == bestSq && static_cast<int>(kv.first) < best)) {
                best = static_cast<int>(kv.first);
                bestSq = sq;
            }
        }
        refOut = best;
        return best >= 0;
    }

    // ------------------------------------------------------------ client: events
    Bytes encodeIntent(const Intent& in) const {
        W w;
        w.u8(in.kind);
        w.i32(in.x); w.i32(in.y); w.i32(in.damage);
        return w.b;
    }
    bool decodeIntent(const Bytes& b, Intent& in) {
        R r(b.data(), b.size());
        in.kind = r.u8();
        in.x = r.i32(); in.y = r.i32(); in.damage = r.i32();
        return r.ok;
    }
    void onEventBatch(int m, R& r) {
        uint32_t count = r.u32();
        if (!r.ok || count > 64) { ++counters_["bad_event_batch"]; return; }
        Mach& M = mach_[static_cast<size_t>(m)];
        for (uint32_t i = 0; i < count && r.ok; ++i) {
            uint32_t seq = r.u32();
            uint32_t len = r.u32();
            if (!r.ok || r.i + len > r.n) return;
            Bytes item(r.p + r.i, r.p + r.i + len);
            r.i += len;
            if (!M.evSeen.insert(seq).second) {
                logApply(m, msgIdem(1, seq), -1, 0, 0, -1, ApplyKind::Pos, false, M.worldEpoch, "duplicate event");
                continue;
            }
            applyEvent(m, seq, item);
        }
        while (M.evSeen.count(M.evAck + 1)) ++M.evAck;
        W w;
        w.u32(M.evAck);
        sendPacket(m, 0, P_EventAck, w.b, false);
    }

    void applyEvent(int m, uint32_t eseq, const Bytes& b) {
        R r(b.data(), b.size());
        uint8_t type = r.u8();
        if (!r.ok) { ++counters_["bad_event"]; return; }
        switch (type) {
            case Ev_State: {
                uint32_t ref = r.u32();
                int x = r.i32(), y = r.i32(), hp = r.i32();
                bool dead = r.u8() != 0;
                uint32_t epoch = r.u32(), aseq = r.u32(), wepoch = r.u32();
                if (r.ok) applyState(m, eseq, ref, x, y, hp, dead, epoch, aseq, wepoch);
                break;
            }
            case Ev_PlayerPos: {
                uint32_t origin = r.u32();
                int x = r.i32(), y = r.i32();
                if (r.ok) applyPlayerPos(m, eseq, static_cast<int>(origin), x, y);
                break;
            }
            case Ev_Door: {
                bool open = r.u8() != 0;
                if (r.ok) applyDoor(m, eseq, open);
                break;
            }
            case Ev_Reset: applyReset(m, eseq, r); break;
            default: ++counters_["bad_event"]; break;
        }
    }

    bool rejectState(int m, Mach& M, const PendingState& p, uint64_t idem, ApplyKind kind, const char* why, bool record) {
        logApply(m, idem, static_cast<int>(p.ref), p.epoch, p.aseq, 0, kind, false, p.wepoch, why);
        if (record) {
            M.pendingStates.push_back(p);
            while (M.pendingStates.size() > 128) M.pendingStates.pop_front();
        }
        return false;
    }

    bool applyState(int m, uint32_t eseq, uint32_t ref, int x, int y, int hp, bool dead, uint32_t epoch, uint32_t aseq,
                    uint32_t wepoch, bool record = true) {
        Mach& M = mach_[static_cast<size_t>(m)];
        PendingState p{eseq, ref, x, y, hp, dead, epoch, aseq, wepoch};
        uint64_t idemPos = msgIdem(1, eseq);
        uint64_t idemHp = msgIdem(2, eseq);
        auto it = M.actors.find(ref);
        if (it == M.actors.end()) return rejectState(m, M, p, idemPos, ApplyKind::Pos, "gone", record);
        ActorView& a = it->second;
        if (wepoch < M.worldEpoch && !bugs_.staleAccept)
            return rejectState(m, M, p, idemPos, ApplyKind::Pos, "stale world epoch", record);
        if (epoch < a.epoch && !bugs_.staleAccept)
            return rejectState(m, M, p, idemPos, ApplyKind::Pos, "stale epoch", record);
        if (eseq <= a.lastEvSeq)
            return rejectState(m, M, p, idemPos, ApplyKind::Pos, "old state event", record);
        bool staleEpoch = epoch < a.epoch;
        bool forceStale = bugs_.staleAccept && (staleEpoch || wepoch < M.worldEpoch);
        if (epoch > a.epoch) { a.epoch = epoch; a.lastSeq = 0; a.deathApplied = false; }
        if (!staleEpoch && !forceStale && aseq <= a.lastSeq)
            return rejectState(m, M, p, idemPos, ApplyKind::Pos, "duplicate seq", record);
        hp = clampi(hp, 0, kHpFull);
        if (forceStale) {
            // The twin takes the stale epoch as truth: it applies the snapshot and its HP/death as well.
            a.hp = dead ? 0 : hp;
            a.dead = dead;
            a.deathApplied = dead;
            counters_["stale_state_accepted"]++;
        } else if (dead) {
            if (bugs_.deathAll && m != 0) {
                // The twin: the death handler runs for every actor it matched, not just the one in the event.
                for (auto& kv : M.actors) {
                    if (kv.first == ref || kv.second.dead) continue;
                    kv.second.hp = 0;
                    kv.second.dead = true;
                    kv.second.deathApplied = true;
                }
                counters_["death_all_kills"]++;
            }
            if (a.dead && a.deathApplied) {
                if (!staleEpoch) a.lastSeq = std::max(a.lastSeq, aseq);
                return rejectState(m, M, p, idemHp, ApplyKind::Hp, "death already applied", record);
            }
            a.hp = 0;
            a.dead = true;
            a.deathApplied = true;
        } else {
            if (!bugs_.hpOverwrite && hp >= a.hp) {
                if (!staleEpoch) a.lastSeq = std::max(a.lastSeq, aseq);
                return rejectState(m, M, p, idemHp, ApplyKind::Hp, "not lower", record);
            }
            if (bugs_.hpOverwrite && hp > a.hp) counters_["hp_heals"]++;
            a.hp = hp;
            a.dead = false;
            a.deathApplied = false;
        }
        a.x = x;
        a.y = y;
        a.authHp = a.hp;
        a.authDead = a.dead;
        if (!staleEpoch) a.lastSeq = std::max(a.lastSeq, aseq);
        a.lastEvSeq = std::max(a.lastEvSeq, eseq);
        logApply(m, idemPos, static_cast<int>(ref), epoch, aseq, 0, ApplyKind::Pos, true, wepoch, "");
        logApply(m, idemHp, static_cast<int>(ref), epoch, aseq, 0, ApplyKind::Hp, true, wepoch, "");
        counters_["state_applied"]++;
        return true;
    }

    void applyPlayerPos(int m, uint32_t eseq, int origin, int x, int y) {
        if (origin < 0 || origin >= n_) return;
        Mach& M = mach_[static_cast<size_t>(m)];
        if (origin == m) {
            logApply(m, msgIdem(4, eseq), static_cast<int>(kPlayerBase + static_cast<uint32_t>(origin)), 0, eseq, origin,
                     ApplyKind::PlayerPos, false, M.worldEpoch, "own echo");
            counters_["own_echoes"]++;
            return;
        }
        PlayerView& p = M.players[origin];
        if (eseq <= p.lastEvSeq) {
            logApply(m, msgIdem(4, eseq), static_cast<int>(kPlayerBase + static_cast<uint32_t>(origin)), 0, eseq, origin,
                     ApplyKind::PlayerPos, false, M.worldEpoch, "old player pos");
            return;
        }
        p.x = x;
        p.y = y;
        p.lastEvSeq = eseq;
        logApply(m, msgIdem(4, eseq), static_cast<int>(kPlayerBase + static_cast<uint32_t>(origin)), 0, eseq, origin,
                 ApplyKind::PlayerPos, true, M.worldEpoch, "");
    }

    void applyDoor(int m, uint32_t eseq, bool open) {
        Mach& M = mach_[static_cast<size_t>(m)];
        if (eseq <= M.doorEvSeq) {
            logApply(m, msgIdem(5, eseq), static_cast<int>(kDoorId), 0, eseq, 0, ApplyKind::Door, false, M.worldEpoch,
                     "old door state");
            return;
        }
        M.doorOpen = open;
        M.doorEvSeq = eseq;
        logApply(m, msgIdem(5, eseq), static_cast<int>(kDoorId), 0, eseq, 0, ApplyKind::Door, true, M.worldEpoch, "");
    }

    void applyReset(int m, uint32_t eseq, R& r) {
        uint32_t wepoch = r.u32();
        uint32_t actorCount = r.u32();
        struct SnapActor {
            uint32_t ref; int x, y, hp; bool dead; uint32_t epoch, seq, evSeq;
        };
        std::vector<SnapActor> actors;
        std::map<uint32_t, uint32_t> snapEv;   // actor -> last host state event the reset baseline includes
        if (actorCount > 64) { ++counters_["bad_reset"]; return; }
        for (uint32_t i = 0; i < actorCount && r.ok; ++i) {
            SnapActor s{};
            s.ref = r.u32(); s.x = r.i32(); s.y = r.i32(); s.hp = r.i32(); s.dead = r.u8() != 0;
            s.epoch = r.u32(); s.seq = r.u32(); s.evSeq = r.u32();
            snapEv[s.ref] = s.evSeq;
            actors.push_back(s);
        }
        uint32_t markerCount = r.u32();
        struct SnapMarker { uint32_t id; int x, y; uint32_t evSeq; };
        std::vector<SnapMarker> markers;
        if (markerCount > 16) { ++counters_["bad_reset"]; return; }
        for (uint32_t i = 0; i < markerCount && r.ok; ++i) {
            SnapMarker s{};
            s.id = r.u32(); s.x = r.i32(); s.y = r.i32(); s.evSeq = r.u32();
            markers.push_back(s);
        }
        bool doorOpen = r.u8() != 0;
        uint32_t doorSeq = r.u32();
        if (!r.ok) { ++counters_["bad_reset"]; return; }
        Mach& M = mach_[static_cast<size_t>(m)];
        if (wepoch < M.worldEpoch) {
            logApply(m, msgIdem(3, eseq), -1, 0, 0, 0, ApplyKind::Reset, false, wepoch, "stale world epoch");
            return;
        }
        uint32_t oldWe = M.worldEpoch;
        M.worldEpoch = wepoch;
        for (auto& s : actors) {
            auto it = M.actors.find(s.ref);
            if (it != M.actors.end() && it->second.epoch == s.epoch && it->second.lastEvSeq > s.evSeq) {
                // A newer authoritative event in the reset's own epoch survives the baseline; a local prediction
                // on top of it does not, and neither does a state from the previous epoch.
                it->second.hp = it->second.authHp;
                it->second.dead = it->second.authDead;
                it->second.deathApplied = it->second.authDead;
                continue;
            }
            ActorView a;
            a.x = s.x; a.y = s.y; a.hp = clampi(s.hp, 0, kHpFull); a.dead = s.dead;
            a.owner = 0; a.epoch = s.epoch; a.lastSeq = s.seq; a.lastEvSeq = s.evSeq; a.deathApplied = s.dead;
            a.authHp = a.hp;
            a.authDead = a.dead;
            M.actors[s.ref] = a;
        }
        for (auto& s : markers) {
            int id = static_cast<int>(s.id);
            if (id == m) continue;   // a machine owns its own player marker
            auto it = M.players.find(id);
            if (it == M.players.end()) continue;
            if (it->second.lastEvSeq > s.evSeq) continue;
            it->second.x = s.x;
            it->second.y = s.y;
            it->second.lastEvSeq = s.evSeq;
        }
        auto self = M.players.find(m);
        if (self != M.players.end()) self->second.lastEvSeq = std::max(self->second.lastEvSeq, eseq);
        if (doorSeq >= M.doorEvSeq) { M.doorOpen = doorOpen; M.doorEvSeq = doorSeq; }
        logApply(m, msgIdem(3, eseq), -1, 0, 0, 0, ApplyKind::Reset, true, wepoch, "");
        uint32_t i = 0;
        for (auto& s : actors) {
            logApply(m, msgIdem(6, (static_cast<uint64_t>(eseq) << 4) | i), static_cast<int>(s.ref), s.epoch, s.seq, 0,
                     ApplyKind::Pos, true, wepoch, "");
            ++i;
        }
        counters_["resets_applied"]++;
        // State events that arrived before this Reset and were rejected (for example a post-load hit that
        // looked like a heal while the old local value was lower) are re-tried against the new baseline.
        if (!M.pendingStates.empty()) {
            std::vector<PendingState> replay;
            for (auto& p : M.pendingStates) {
                auto it = snapEv.find(p.ref);
                if (it != snapEv.end() && p.eseq > it->second) replay.push_back(p);
            }
            M.pendingStates.clear();
            std::sort(replay.begin(), replay.end(), [](const PendingState& a, const PendingState& b) { return a.eseq < b.eseq; });
            for (auto& p : replay)
                applyState(m, p.eseq, p.ref, p.x, p.y, p.hp, p.dead, p.epoch, p.aseq, p.wepoch, false);
            if (!replay.empty()) counters_["states_replayed_after_reset"] += replay.size();
        }
        if (wepoch > oldWe) {
            M.intents.clear();
            M.intentAcked = 0;
            // Re-assert the local marker in the new world epoch; the host may not have applied it before the load.
            Intent in;
            in.kind = I_Move;
            auto it = M.players.find(m);
            in.x = it == M.players.end() ? 0 : it->second.x;
            in.y = it == M.players.end() ? 0 : it->second.y;
            M.intents.push_back(encodeIntent(in));
            counters_["reasserts"]++;
        }
    }

    void onClientState(int m, int from, R& r) {
        uint32_t ref = r.u32();
        (void)r.i32(); (void)r.i32(); (void)r.i32(); (void)r.u8();
        uint32_t epoch = r.u32(), seq = r.u32(), wepoch = r.u32();
        if (!r.ok) return;
        counters_["client_publish_attempts"]++;
        logApply(m, msgIdem(8, (static_cast<uint64_t>(from) << 32) | (seq & 0xFFFFFFFFull)), static_cast<int>(ref),
                 epoch, seq, from, ApplyKind::Pos, false, wepoch, "not owner");
    }

    // ------------------------------------------------------------ ops
    void doMove(int m, int x, int y) {
        x = clampi(x, 0, 1000);
        y = clampi(y, 0, 1000);
        Mach& M = mach_[static_cast<size_t>(m)];
        auto it = M.players.find(m);
        if (it != M.players.end()) { it->second.x = x; it->second.y = y; }
        if (m == 0) {
            emitPlayerPos(0);
            counters_["host_moves"]++;
            return;
        }
        Intent in;
        in.kind = I_Move;
        in.x = x;
        in.y = y;
        M.intents.push_back(encodeIntent(in));
        counters_["move_intents"]++;
    }

    int aimOffset(uint32_t seq, int machine, int salt) {
        uint32_t v = (seq * 37u + static_cast<uint32_t>(machine) * 17u + static_cast<uint32_t>(salt) * 29u) % (2u * static_cast<uint32_t>(kAimSpreadDm) + 1u);
        return static_cast<int>(v) - kAimSpreadDm;
    }

    void doHit(int m, int slot, int damageOp) {
        int damage = clampi(damageOp, 1, 100) * 10;
        Mach& M = mach_[static_cast<size_t>(m)];
        std::vector<uint32_t> live;
        for (auto& kv : M.actors) if (!kv.second.dead) live.push_back(kv.first);
        if (live.empty()) { counters_["hits_no_live_target"]++; return; }
        uint32_t ref = live[static_cast<size_t>(((slot % static_cast<int>(live.size())) + static_cast<int>(live.size())) % static_cast<int>(live.size()))];
        const ActorView& a = M.actors[ref];
        if (m == 0) {
            uint32_t hs = static_cast<uint32_t>(++hostLocalIntentSeq_);
            int x = a.x + aimOffset(hs, 0, 1);
            int y = a.y + aimOffset(hs, 0, 2);
            Intent in;
            in.kind = I_Hit; in.x = x; in.y = y; in.damage = damage;
            hostIntent(0, hs, M.worldEpoch, in);
            counters_["host_hits"]++;
            return;
        }
        uint32_t seq = static_cast<uint32_t>(M.intents.size()) + 1;
        Intent in;
        in.kind = I_Hit;
        in.x = a.x + aimOffset(seq, m, 1);
        in.y = a.y + aimOffset(seq, m, 2);
        in.damage = damage;
        M.intents.push_back(encodeIntent(in));
        // Local prediction, the way CombatAuthority.PredictDamage feeds the client's screen. The host's
        // authoritative state either matches it or is lower, so the lower-HP merge reconciles it.
        ActorView& target = M.actors[ref];
        target.hp = std::max(0, target.hp - damage);
        if (target.hp == 0) { target.dead = true; target.deathApplied = true; }
        counters_["client_predictions"]++;
        M.hitHist.push_back(in);
        while (M.hitHist.size() > 16) M.hitHist.pop_front();
        counters_["hit_intents"]++;
    }

    void doActivate(int m) {
        if (m == 0) {
            uint32_t seq = static_cast<uint32_t>(++hostLocalIntentSeq_);
            Intent in;
            in.kind = I_Activate;
            hostIntent(0, seq, mach_[0].worldEpoch, in);
            counters_["host_activations"]++;
            return;
        }
        Intent in;
        in.kind = I_Activate;
        mach_[static_cast<size_t>(m)].intents.push_back(encodeIntent(in));
        counters_["activate_intents"]++;
    }

    void doSave(int m) {
        if (m != 0) return;
        Mach& H = mach_[0];
        saved_ = SavedWorld();
        saved_.has = true;
        saved_.doorOpen = H.doorOpen;
        for (int i = 0; i < kActorCount; ++i) {
            auto it = H.actors.find(kActorBase + static_cast<uint32_t>(i));
            if (it == H.actors.end()) continue;
            saved_.hp[i] = it->second.hp;
            saved_.dead[i] = it->second.dead;
        }
        counters_["saves"]++;
    }

    void doLoad(int m) {
        if (m != 0 || !saved_.has) { counters_["loads_ignored"]++; return; }
        Mach& H = mach_[0];
        counters_["loads"]++;
        // Requests queued in the old world must not be applied to the new one.
        for (auto& p : deferred_)
            logApply(0, p.idem, -1, 0, p.seq, p.client, ApplyKind::Intent, false, p.worldEpoch, "stale world epoch at load");
        deferred_.clear();
        ++H.worldEpoch;
        logOwn(OwnEvent::WorldEpoch, -1, -1, -1, H.worldEpoch);
        counters_["world_epochs"]++;
        for (int i = 0; i < kActorCount; ++i) {
            uint32_t ref = kActorBase + static_cast<uint32_t>(i);
            auto it = H.actors.find(ref);
            if (it == H.actors.end()) continue;
            ActorView& a = it->second;
            a.hp = saved_.hp[i];
            a.dead = saved_.dead[i];
            a.epoch = ++epochCtr_;
            a.owner = 0;
            a.lastSeq = 0;
            a.deathApplied = a.dead;
            pubSeq_[ref] = 0;
            logOwn(OwnEvent::Grant, static_cast<int>(ref), 0, 0, a.epoch);
            counters_["own_grants"]++;
        }
        H.doorOpen = saved_.doorOpen;
        for (int c = 1; c < n_; ++c) {
            nextIntent_[c] = 1;
            bufferedIntent_[c].clear();
            intentAck_[c] = 0;
        }
        transition_ = true;
        transitionAt_ = now_ + 300;
        emitReset();
        for (int i = 0; i < kActorCount; ++i) emitState(kActorBase + static_cast<uint32_t>(i));
        counters_["load_resets"]++;
    }

    void doSetLink(const Op& op) {
        if (profileOwnsLink_ || frozen_) return;
        LinkParams link = net_.link();
        link.minLatencyMs = static_cast<uint32_t>(std::max(0, op.a));
        link.maxLatencyMs = std::max<uint32_t>(link.minLatencyMs, static_cast<uint32_t>(std::max(0, op.b)));
        link.loss = std::max(0, std::min(1000, op.c)) / 1000.0;
        link.duplicate = std::max(0, std::min(1000, op.d)) / 1000.0;
        net_.setLink(link);
        counters_["link_changes"]++;
    }

    void doStale(const Op& op) {
        int from = ((op.a % n_) + n_) % n_;
        int to = ((op.m % n_) + n_) % n_;
        if (from == to) return;
        Mach& S = mach_[static_cast<size_t>(from)];
        if (op.c == 1 && !S.ring[to].empty()) {
            const Bytes& raw = S.ring[to][static_cast<size_t>(((op.b % static_cast<int>(S.ring[to].size())) + static_cast<int>(S.ring[to].size())) % static_cast<int>(S.ring[to].size()))];
            counters_["stale_raw_injected"]++;
            net_.send(from, to, raw);
            return;
        }
        if (from == 0) {
            injectHostContent(op.b);
        } else {
            injectClientPublish(from, to);
        }
    }

    // Old content in a fresh event. Even b: truly stale metadata (older epoch), lowest HP, so the epoch check is
    // the only defence left. Odd b: old HP stamped with the current epoch, so the lower-HP merge is the only
    // defence left (this is what the hp_overwrite twin breaks).
    void appendLateReplays() {
        Mach& H = mach_[0];
        if (lateReplayDone_) return;
        lateReplayDone_ = true;
        // A pre-load death, stamped with the previous ownership epoch.
        for (auto& kv : H.actors) {
            ActorView& a = kv.second;
            if (a.epoch <= 1) continue;
            uint32_t wepoch = H.worldEpoch > 0 ? H.worldEpoch - 1 : 0;
            a.lastEvSeq = appendStateEvent(kv.first, a.x, a.y, 0, true, a.epoch - 1, 1, wepoch);
            counters_["late_epoch_replay"]++;
            break;
        }
        // An older, higher HP stamped with the current epoch (a late heal).
        const HistState* pick = nullptr;
        for (auto& h : hist_) {
            auto it = H.actors.find(h.ref);
            if (it == H.actors.end()) continue;
            if (h.hp <= it->second.hp) continue;
            if (!pick || h.hp > pick->hp) pick = &h;
        }
        if (pick) {
            auto it = H.actors.find(pick->ref);
            ActorView& a = it->second;
            a.lastEvSeq = appendStateEvent(pick->ref, pick->x, pick->y, pick->hp, false, a.epoch, ++pubSeq_[pick->ref], H.worldEpoch);
            counters_["late_hp_replay"]++;
        } else {
            for (auto& kv : H.actors) {
                ActorView& a = kv.second;
                int healed = a.hp + 100;
                if (healed > kHpFull) continue;
                a.lastEvSeq = appendStateEvent(kv.first, a.x, a.y, healed, false, a.epoch, ++pubSeq_[kv.first], H.worldEpoch);
                counters_["late_hp_replay"]++;
                break;
            }
        }
    }

    uint32_t appendStateEvent(uint32_t ref, int x, int y, int hp, bool dead, uint32_t epoch, uint32_t seq, uint32_t wepoch) {
        W w;
        w.u8(Ev_State); w.u32(ref); w.i32(x); w.i32(y); w.i32(hp); w.u8(dead ? 1 : 0);
        w.u32(epoch); w.u32(seq); w.u32(wepoch);
        return appendEvent(w.b);
    }

    // Two deliberate replays, both appended as fresh reliable events (old content in a fresh packet):
    //  - a pre-load death with the previous ownership epoch: only the epoch checks can reject it;
    //  - an old higher HP stamped with the current epoch: only the lower-HP merge can reject it.
    // The Stale op asks for one replay; injecting both keeps each twin's oracle reachable in a short run.
    void injectHostContent(int b) {
        (void)b;
        Mach& H = mach_[0];
        bool injected = false;
        for (auto& kv : H.actors) {
            ActorView& a = kv.second;
            if (a.epoch <= 1) continue;
            uint32_t wepoch = H.worldEpoch > 0 ? H.worldEpoch - 1 : 0;
            a.lastEvSeq = appendStateEvent(kv.first, a.x, a.y, 0, true, a.epoch - 1, 1, wepoch);
            counters_["stale_epoch_content_injected"]++;
            injected = true;
            break;
        }
        const HistState* pick = nullptr;
        for (auto& h : hist_) {
            auto it = H.actors.find(h.ref);
            if (it == H.actors.end() || it->second.dead) continue;
            if (h.hp <= it->second.hp) continue;
            if (!pick || h.hp > pick->hp) pick = &h;
        }
        if (pick) {
            auto it = H.actors.find(pick->ref);
            ActorView& a = it->second;
            a.lastEvSeq = appendStateEvent(pick->ref, pick->x, pick->y, pick->hp, pick->dead, a.epoch, ++pubSeq_[pick->ref], H.worldEpoch);
            counters_["stale_hp_content_injected"]++;
            injected = true;
        } else {
            for (auto& kv : H.actors) {
                ActorView& a = kv.second;
                if (a.dead || a.hp >= kHpFull) continue;
                int healed = std::min(kHpFull, a.hp + 100);
                a.lastEvSeq = appendStateEvent(kv.first, a.x, a.y, healed, false, a.epoch, ++pubSeq_[kv.first], H.worldEpoch);
                counters_["stale_hp_content_injected"]++;
                injected = true;
                break;
            }
        }
        if (!injected) counters_["stale_content_skipped"]++;
    }

    void injectClientPublish(int from, int to) {
        Mach& S = mach_[static_cast<size_t>(from)];
        if (to == 0 && !S.hitHist.empty()) {
            // Replay an old hit intent (old position/damage) in a fresh intent packet. The host may match it to
            // another actor or reject it as no match; this is how the 4 m matcher sees stale positions.
            const Intent& old = S.hitHist[static_cast<size_t>(static_cast<size_t>(injectCounter_) % S.hitHist.size())];
            S.intents.push_back(encodeIntent(old));
            ++injectCounter_;
            counters_["stale_hit_intent_injected"]++;
            return;
        }
        if (S.actors.empty()) return;
        auto it = S.actors.begin();
        std::advance(it, static_cast<long>(static_cast<size_t>(from) % S.actors.size()));
        W w;
        w.u32(it->first); w.i32(it->second.x); w.i32(it->second.y); w.i32(it->second.hp);
        w.u8(it->second.dead ? 1 : 0);
        w.u32(it->second.epoch);
        w.u32(it->second.lastSeq + 1);
        w.u32(S.worldEpoch);
        sendPacket(from, to, P_ClientState, w.b);
        counters_["stale_client_publish_injected"]++;
    }

    // ------------------------------------------------------------ state
    Bugs bugs_;
    LossyLink net_;
    int n_ = 0;
    bool profileOwnsLink_ = false;
    bool frozen_ = false;
    uint64_t now_ = 0;
    uint64_t nextPump_ = 50;
    std::vector<Mach> mach_;

    // host-only state
    std::vector<Bytes> evLog_;
    std::map<int, uint32_t> eventAck_;
    std::map<int, uint32_t> eventSentTo_;
    std::map<int, uint32_t> nextIntent_;
    std::map<int, uint32_t> intentAck_;
    std::map<int, std::map<uint32_t, Intent>> bufferedIntent_;
    std::map<int, uint32_t> markerEvSeq_;
    std::map<uint32_t, uint32_t> pubSeq_;
    std::deque<PendingActivate> deferred_;
    std::deque<HistState> hist_;
    SavedWorld saved_;
    bool transition_ = false;
    bool lateReplayDone_ = false;
    uint64_t transitionAt_ = 0;
    uint32_t epochCtr_ = 1;
    uint32_t injectCounter_ = 0;
    uint32_t doorEvSeq_ = 0;
    uint32_t hostLocalIntentSeq_ = 0;
};

std::unique_ptr<ITarget> makePopCoop(const Scenario& s, std::string* err) {
    Bugs b;
    for (auto& name : s.bugs)
        if (!setBug(b, name)) { if (err) *err = "unknown bug class for target popcoop: " + name; return nullptr; }
    return std::make_unique<PopCoopTarget>(s, b);
}

const TargetRegistrar kRegisterPopCoop(TargetInfo{
    "popcoop",
    "PopCoop combat/ownership/HP-merge/deferred-interaction rules model (game-free); 5 mutation twins",
    std::vector<std::string>(kBugNames, kBugNames + sizeof kBugNames / sizeof *kBugNames),
    makePopCoop});

}  // namespace
}  // namespace coopfuzz
