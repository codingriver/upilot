"""Explicit finite bulk cleanup, not a scheduler or an unconditional queue reset."""
from __future__ import annotations

import asyncio
import json
import os
from pathlib import Path
import secrets
import time

from ..protocol import new_id, now_ms
from ..queue_audit import safe_text
from ..responses import fail, ok
from ..service_maintenance import same_path
from ..output_paths import QUEUE_CLEANUP, output_path, state_read_path


def _write_journal(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_suffix('.' + secrets.token_hex(8) + '.tmp')
    try:
        with temporary.open('x', encoding='utf-8') as stream:
            json.dump(value, stream, ensure_ascii=False, sort_keys=True)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        temporary.unlink(missing_ok=True)


class QueueBulkMixin:
    def _bulk_path(self, project, identity):
        if not isinstance(identity, str) or not identity.startswith('bulk-') or any(
                c not in 'abcdefghijklmnopqrstuvwxyz0123456789-' for c in identity):
            raise ValueError('Invalid bulk request identity.')
        return output_path(project, QUEUE_CLEANUP) / (identity + '.json')

    @staticmethod
    def _bulk_membership(inventory):
        return sorted((row['type'], row['id']) for row in inventory.get('items', []))

    async def queue_bulk(self, kind, target, action, reason, dry_run, token, expected_project):
        from .queue_service import authorization
        request = new_id('bulk')
        try:
            project = self._queue_project(allow_disconnected=action == 'force_clear_status')
            if expected_project and not same_path(project, expected_project):
                return fail(request, 'QUEUE_PROJECT_MISMATCH', 'Target project changed.')
            if kind != 'All':
                return fail(request, 'QUEUE_INVALID_ARGUMENTS', 'Bulk actions require targetType=All.')
            if action == 'force_clear_status':
                path = self._bulk_path(project, target)
                path = state_read_path(Path(project), QUEUE_CLEANUP / path.name)
                value = self.__dict__.get('_queue_bulk_results', {}).get(target)
                value = dict(value) if value is not None else json.loads(path.read_text(encoding='utf-8'))
                if not same_path(project, value.get('projectPath', '')):
                    raise ValueError('Journal project mismatch.')
                if value['status'] == 'running' and target not in self.__dict__.get('_queue_bulk_handles', {}):
                    value.update(status='interrupted_unconfirmed', dispatchComplete=False, allCleared=False)
                inventory = await self.queue_inventory()
                current = inventory.data if inventory.ok else {}
                value.update(allCleared=current.get('complete') is True and current.get('items') == [],
                    remaining=current.get('items', []), issues=current.get('issues', ['QUEUE_INVENTORY_UNCONFIRMED']),
                    observedAt=now_ms())
                return ok(request, value)
            if target != '*' or not reason.strip() or len(reason) > 256:
                return fail(request, 'QUEUE_INVALID_ARGUMENTS', 'Use targetId=* and a short reason.')
            previews = self.__dict__.setdefault('_queue_bulk_previews', {})
            for key in list(previews):
                if previews[key]['expires'] < time.monotonic():
                    del previews[key]
            if dry_run:
                if len(previews) >= 16:
                    return fail(request, 'QUEUE_PREVIEW_LIMIT', 'Too many bulk previews.')
                inventory = await self.queue_inventory()
                if not inventory.ok:
                    return inventory
                rows = []
                for row in inventory.data['items']:
                    candidates = {
                        "Task": ["cancel"], "Operation": ["cancel"], "Test": ["cancel"],
                        "Capture": ["stop"], "WriteBatch": ["cancel"],
                    }.get(row["type"], [])
                    chosen = dict(type=row['type'], id=row['id'], action='', status='unsupported',
                                  reason=row.get('unsupportedReason') or 'No safe adapter.')
                    for candidate in candidates:
                        preview = await self.queue_cleanup(target_type=row['type'], target_id=row['id'],
                            action=candidate, reason=reason)
                        if preview.ok and preview.data.get('status') == 'not_found':
                            chosen.update(action=candidate, status='not_found', reason='Already ended.')
                            break
                        if preview.ok:
                            chosen.update(action=candidate, status='ready', reason='', token=preview.data['confirmToken'])
                            break
                        chosen['reason'] = preview.error.message
                    rows.append(chosen)
                token = secrets.token_urlsafe(32)
                value = dict(projectPath=project, reason=reason, rows=rows, expires=time.monotonic() + 120,
                             membership=self._bulk_membership(inventory.data), requestId=request)
                previews[token] = value
                return ok(request, dict(dryRun=True, projectPath=project, requestId=request, confirmToken=token, expiresInSeconds=120,
                    allowed=authorization(project)[0], complete=inventory.data['complete'], issues=inventory.data['issues'],
                    targets=[{k: v for k, v in row.items() if k != 'token'} for row in rows],
                    warning='Cooperative stops only; no recovery or administrative release. Failed stops may require a project hard stop.'))
            allowed, denial = authorization(project)
            if not allowed:
                return fail(request, denial, 'Queue cleanup permission is disabled.')
            if not expected_project:
                return fail(request, 'QUEUE_PROJECT_REQUIRED', 'Apply requires the preview project.')
            value = previews.pop(token, None)
            if not value or value['expires'] < time.monotonic() or value['reason'] != reason or value['projectPath'] != project:
                return fail(request, 'QUEUE_PREVIEW_CHANGED', 'Preview expired/consumed/changed; nothing dispatched.')
            handles = self.__dict__.setdefault('_queue_bulk_handles', {})
            if any(not handle.done() for handle in handles.values()):
                return fail(request, 'QUEUE_BULK_BUSY', 'Observe the original bulk request; do not resubmit.')
            inventory = await self.queue_inventory()
            if not inventory.ok or self._bulk_membership(inventory.data) != value['membership']:
                return fail(request, 'QUEUE_PREVIEW_CHANGED', 'Queue membership changed; nothing dispatched.')
            # Validate every ready target before the first mutation. Individual adapters recheck again at dispatch.
            for row in value['rows']:
                if row['status'] != 'ready':
                    continue
                child = self.__dict__.get('_queue_previews', {}).get(row['token'])
                from .queue_service import fingerprint
                original = await self._queue_target(row['type'], row['id'], row['action'])
                signature = fingerprint([project, row['type'], row['id'], row['action'], reason, original])
                if not child or child[0] < time.monotonic() or child[1] != signature:
                    return fail(request, 'QUEUE_PREVIEW_CHANGED', 'A target changed; nothing dispatched.')
            request = value['requestId']
            journal = dict(requestId=request, projectPath=project, status='running', dispatchComplete=False,
                allCleared=False, startedAt=now_ms(), reason=safe_text(reason),
                targets=[{k: v for k, v in row.items() if k != 'token'} for row in value['rows']])
            path = self._bulk_path(project, request)
            # Journals are evidence, never a prerequisite for stopping work.
            results = self.__dict__.setdefault('_queue_bulk_results', {})
            results[request] = journal
            for old in list(results):
                if len(results) <= 64:
                    break
                if results[old].get('terminal') and old != request:
                    del results[old]
            try:
                _write_journal(path, journal)
            except Exception as exc:
                journal['persistenceError'] = safe_text(str(exc))
            handles[request] = asyncio.create_task(self._execute_bulk(path, journal, value), name=request)
            return ok(request, dict(requestId=request, projectPath=project, status='running', allCleared=False,
                                   nextAction='Observe action=force_clear_status with this requestId; never replay apply.'))
        except Exception as exc:
            return fail(request, 'QUEUE_BULK_FAILED', safe_text(str(exc)))

    async def _execute_bulk(self, path, journal, preview):
        from .queue_service import authorization
        deadline = time.monotonic() + 60
        closed = False

        def archive():
            try:
                _write_journal(path, journal)
            except Exception as exc:
                journal['persistenceError'] = safe_text(str(exc))

        async def dispatch_and_observe():
            for row, output in zip(preview['rows'], journal['targets']):
                if closed:
                    return
                if not same_path(self._queue_project(), journal['projectPath']) or not authorization(journal['projectPath'])[0]:
                    raise ValueError('Project/authorization changed; remaining requests not sent.')
                if row['status'] != 'ready':
                    continue
                self.__dict__.setdefault('_soft_stop_deadlines', {}).setdefault((row['type'], row['id']), deadline)
                output['status'] = 'ending'
                archive()
                result = await self.queue_cleanup(target_type=row['type'], target_id=row['id'], action=row['action'],
                    reason=preview['reason'], dry_run=False, confirm_token=row['token'],
                    expected_project_path=journal['projectPath'])
                if closed:
                    return
                output.update(status='observed' if result.ok else 'failed',
                    resultStatus=(result.data or {}).get('status', ''),
                    requestId=result.request_id, reason='' if result.ok else result.error.code)
                archive()
            journal['dispatchComplete'] = True
            # Observe only original targets; unrelated new work is not ours to stop.
            while not closed:
                pending = False
                for row in preview['rows']:
                    if row['status'] != 'ready':
                        continue
                    value = await self._queue_target(row['type'], row['id'])
                    if value and not (value.get('terminal') or value.get('endedAt') or value.get('active') is False):
                        pending = True
                if not pending:
                    break
                await asyncio.sleep(min(1, max(0, deadline - time.monotonic())))
            inventory = await self.queue_inventory()
            if closed:
                return
            data = inventory.data if inventory.ok else {}
            journal.update(status='finished', terminal=True, finishedAt=now_ms(),
                allCleared=data.get('complete') is True and not data.get('items'),
                remaining=data.get('items', []), issues=data.get('issues', ['QUEUE_INVENTORY_UNCONFIRMED']) if inventory.ok else ['QUEUE_INVENTORY_UNCONFIRMED'])

        work = asyncio.create_task(dispatch_and_observe())
        work.add_done_callback(lambda task: task.exception() if not task.cancelled() else None)
        try:
            done, _ = await asyncio.wait({work}, timeout=max(0, deadline - time.monotonic()))
            if not done:
                closed = True
                work.cancel() # Never join a cancellation-resistant cleanup.
                journal.update(status='timed_out', terminal=True, allCleared=False, finishedAt=now_ms())
            else:
                work.result()
        except asyncio.CancelledError:
            closed = True
            work.cancel()
            journal.update(status='aborted', terminal=True, allCleared=False, finishedAt=now_ms())
        except Exception as exc:
            journal.update(status='aborted', terminal=True, allCleared=False, error=safe_text(str(exc)), finishedAt=now_ms())
        finally:
            closed = True
            archive()
            self.__dict__.get('_queue_bulk_handles', {}).pop(journal['requestId'], None)
