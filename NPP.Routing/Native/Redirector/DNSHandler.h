#pragma once
#ifndef DNSHANDLER_H
#define DNSHANDLER_H
#include "Based.h"
#include "TrafficObservation.h"

namespace DNSHandler
{
	bool INIT();
	void FREE();
	void Activate(ENDPOINT_ID id);
	void Cancel(ENDPOINT_ID id);

	bool IsDNS(PSOCKADDR_IN6 target);

	void CreateHandler(ENDPOINT_ID id, PSOCKADDR_IN6 target, const char* packet, int length,
		PNF_UDP_OPTIONS options, DownloadCounter downloads);
}

#endif
