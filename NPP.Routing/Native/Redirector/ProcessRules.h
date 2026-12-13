#pragma once
#include "TrafficObservation.h"

#include <algorithm>
#include <unordered_map>

struct CompiledRule
{
	wstring path;
	wstring owner;
	optional<wregex> legacyPattern;
	DownloadCounter downloads = make_shared<atomic_ullong>(0);

	bool Directory() const { return !path.empty() && path.back() == L'\\'; }
};

using ProcessRules = vector<CompiledRule>;
extern atomic<shared_ptr<const ProcessRules>> compiledHandleRules;

inline bool EqualPath(wstring_view left, wstring_view right)
{
	return left.size() == right.size() && (left.empty() ||
		CompareStringOrdinal(left.data(), static_cast<int>(left.size()),
			right.data(), static_cast<int>(right.size()), TRUE) == CSTR_EQUAL);
}

inline const CompiledRule* MatchProcess(const ProcessRules& rules, const wstring& image)
{
	const CompiledRule* directory = nullptr;
	for (const auto& rule : rules)
	{
		if (rule.legacyPattern)
		{
			if (regex_search(image, *rule.legacyPattern)) return &rule;
		}
		else if (!rule.Directory())
		{
			if (EqualPath(image, rule.path)) return &rule;
		}
		else if ((!directory || rule.path.size() > directory->path.size()) && image.size() > 4 &&
			EqualPath(wstring_view(image).substr(image.size() - 4), L".exe") &&
			image.size() > rule.path.size() && EqualPath(wstring_view(image).substr(0, rule.path.size()), rule.path))
		{
			directory = &rule;
		}
	}
	return directory;
}

// The counter is also the rule's lifetime token. Re-adding a deleted rule creates a new token.
class ProcessOwnership
{
	struct Process
	{
		ULONGLONG created;
		wstring image;
		weak_ptr<atomic_ullong> inherited;
	};

	mutex gate;
	unordered_map<DWORD, Process> processes;

	static DownloadCounter Active(const Process& process, const ProcessRules& rules)
	{
		auto token = process.inherited.lock();
		if (token && any_of(rules.begin(), rules.end(), [&](const auto& rule) { return rule.downloads == token; }))
			return token;
		return {};
	}

public:
	void Created(DWORD pid, ULONGLONG created, DWORD parent, wstring image, const ProcessRules& rules)
	{
		lock_guard lock(gate);
		auto existing = processes.find(pid);
		if (existing != processes.end() && existing->second.created > created) return;

		DownloadCounter inherited;
		auto ancestor = processes.find(parent);
		if (parent != pid && ancestor != processes.end() && ancestor->second.created <= created)
		{
			if (auto rule = MatchProcess(rules, ancestor->second.image))
				inherited = rule->downloads;
			else
				inherited = Active(ancestor->second, rules);
		}
		// A startup snapshot and the event stream may describe the same instance.
		if (existing != processes.end() && existing->second.created == created)
		{
			if (!inherited) inherited = Active(existing->second, rules);
			if (image.empty()) image = existing->second.image;
		}
		processes.insert_or_assign(pid, Process{ created, move(image), inherited });
	}

	void Exited(DWORD pid, ULONGLONG created)
	{
		lock_guard lock(gate);
		auto it = processes.find(pid);
		if (it != processes.end() && it->second.created == created) processes.erase(it);
	}

	DownloadCounter Inherited(DWORD pid, ULONGLONG created, const ProcessRules& rules)
	{
		lock_guard lock(gate);
		auto it = processes.find(pid);
		if (it == processes.end() || it->second.created != created) return {};
		return Active(it->second, rules);
	}

	void Remember(DWORD pid, ULONGLONG created, const DownloadCounter& token)
	{
		lock_guard lock(gate);
		auto it = processes.find(pid);
		if (it != processes.end() && it->second.created == created) it->second.inherited = token;
	}

	void Clear()
	{
		lock_guard lock(gate);
		processes.clear();
	}
};

extern ProcessOwnership processOwnership;
bool TryGetProcessIdentity(DWORD id, wstring& name, FILETIME& creationTime);
inline ULONGLONG CreationKey(FILETIME time)
{
	return (static_cast<ULONGLONG>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
}
void StartProcessTracking();
void StopProcessTracking();
