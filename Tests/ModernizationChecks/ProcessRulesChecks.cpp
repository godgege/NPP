#include "ProcessRules.h"
#include <cassert>

// Exercise process-instance reuse deterministically without loading a driver.
int main()
{
	const ProcessRules rules{
		{ L"C:\\Apps\\Client\\", L"main", nullopt },
		{ L"C:\\Apps\\Client\\Private\\", L"nested", nullopt },
		{ L"C:\\Apps\\Client\\Private\\Helper.exe", L"file", nullopt }
	};
	assert(MatchProcess(rules, L"c:\\APPS\\client\\PRIVATE\\helper.exe") == &rules[2]);
	assert(MatchProcess(rules, L"c:\\Apps\\Client\\Private\\bin\\Next.exe") == &rules[1]);
	assert(MatchProcess(rules, L"c:\\Apps\\Client-Beta\\Private\\Helper.exe") == nullptr);
	assert(MatchProcess(rules, L"c:\\Apps\\Client\\Private\\Helper.exe.extra") == nullptr);

	ProcessOwnership processes;
	processes.Created(10, 100, 0, L"C:\\Apps\\Client\\App.exe", rules);
	processes.Created(11, 101, 10, L"C:\\Other\\Launcher.exe", rules);
	processes.Exited(10, 100);
	processes.Created(12, 102, 11, L"C:\\Other\\Worker.exe", rules);
	processes.Exited(11, 101);
	assert(!processes.Inherited(11, 101, rules));
	assert(processes.Inherited(12, 102, rules) == rules[0].downloads);
	assert(!processes.Inherited(12, 103, rules));
	assert(!processes.Inherited(12, 102, {}));
	const ProcessRules replaced{ { rules[0].path, L"replacement", nullopt } };
	assert(!processes.Inherited(12, 102, replaced));

	// A late exit or start from an older instance cannot erase or overwrite the new PID.
	processes.Created(10, 200, 0, rules[2].path, rules);
	processes.Created(12, 201, 10, L"C:\\Other\\Worker.exe", rules);
	processes.Exited(12, 102);
	processes.Created(12, 102, 0, L"C:\\Other\\Old.exe", rules);
	assert(processes.Inherited(12, 201, rules) == rules[2].downloads);
	assert(!processes.Inherited(12, 102, rules));
	processes.Created(13, 199, 10, L"C:\\Other\\Unrelated.exe", rules);
	assert(!processes.Inherited(13, 199, rules));
	processes.Clear();
	assert(!processes.Inherited(12, 201, rules));
	puts("Process rule precedence, lifetime and PID reuse checks passed.");
}
