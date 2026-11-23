#!/usr/bin/env python3
"""
Reads the enterprise plant dataset (fixtures/enterprise_plant_dataset.json) for the fleet simulator
(topology.py) and the mock CMI runner. Looked up from the repository checkout, the working directory,
/workspace (the simulator containers mount the fixtures there) and /app (Dockerfile.simulated-pc copies them).
"""

import os
import json
from typing import Dict, List, Any, Optional

_DATASET_RELATIVE = os.path.join("fixtures", "enterprise_plant_dataset.json")
_CACHED_DATASET: Optional[Dict[str, Any]] = None


def _dataset_path() -> Optional[str]:
    repo_root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
    for base in (repo_root, os.getcwd(), "/workspace", "/app"):
        path = os.path.abspath(os.path.join(base, _DATASET_RELATIVE))
        if os.path.exists(path):
            return path
    return None


def load_enterprise_dataset() -> Dict[str, Any]:
    global _CACHED_DATASET
    if _CACHED_DATASET is None:
        path = _dataset_path()
        if path is None:
            raise FileNotFoundError(f"Cannot find {_DATASET_RELATIVE} in the checkout, the working directory, /workspace or /app.")
        with open(path, "r", encoding="utf-8") as f:
            _CACHED_DATASET = json.load(f)
    return _CACHED_DATASET


def get_all_client_pcs() -> List[Dict[str, Any]]:
    return load_enterprise_dataset().get('clientPcs', [])


def get_client_pc_by_hostname(hostname: str) -> Optional[Dict[str, Any]]:
    target = hostname.upper().strip()
    return next((pc for pc in get_all_client_pcs() if pc.get('hostname', '').upper() == target), None)
