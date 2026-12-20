# Shared rendering facts

Editor-only collection DTOs and conservative, versioned rules. This assembly has no plugin setting, scan queue, lifecycle controller, AssetProbe types or profiler recorder. Rendering Diagnostics consumes these facts; another optional adapter can project the same facts without duplicating collection logic.

Asset identities use GUID/localFileId where available; saved scene identities retain GlobalObjectId; transient identities include the current domain. Wire-only identity resolution requires the accepted domain. AABB/frustum intersection is geometric evidence, never actual occlusion/rendering evidence.
