"""Finite bulk cleanup safety and Editor HTTP boundary; no real Unity state touched."""
import asyncio
import json
from pathlib import Path
from types import SimpleNamespace

import pytest
from starlette.requests import Request
from upilot_mcp.queue_http import cleanup_endpoint
from upilot_mcp.responses import ok
from test_queue_cleanup import Service


def args():
    return dict(target_type='All', target_id='*', action='force_clear_all', reason='fixture only')


async def prepare(service):
    result = await service.queue_cleanup(**args())
    assert result.ok, result
    return dict(args(), dry_run=False, confirm_token=result.data['confirmToken'],
                expected_project_path=service.server.state.project_path), result.data


async def finish(service, response):
    assert response.ok, response
    task = service._queue_bulk_handles.get(response.data['requestId'])
    if task:
        await task
    return await service.queue_cleanup(target_type='All', target_id=response.data['requestId'],
        action='force_clear_status', expected_project_path=service.server.state.project_path)


def test_bulk_single_use_and_incomplete_inventory_never_claims_all_cleared(tmp_path):
    async def run():
        service = Service(tmp_path)
        service.task('original')
        apply, preview = await prepare(service)
        assert not service.calls
        result = await service.queue_cleanup(**apply)
        assert result.data['requestId'] == preview['requestId']
        status = await finish(service, result)
        assert service.calls == ['original']
        assert not status.data['allCleared']
        assert status.data['dispatchComplete']
        assert not (await service.queue_cleanup(**apply)).ok
        assert service.calls == ['original']
    asyncio.run(run())
