import type { FolderTreeNode } from '../types/models';

/**
 * Walk the folder tree and build a map of folderId -> effectiveReadOnly.
 * A folder is effectively read-only if it or any ancestor has isReadOnly=true.
 */
export function buildEffectiveReadOnlyMap(tree: FolderTreeNode | null): Map<number, boolean> {
  const map = new Map<number, boolean>();
  if (!tree) return map;

  function walk(node: FolderTreeNode, parentEffective: boolean) {
    const effective = parentEffective || node.isReadOnly;
    map.set(node.id, effective);
    for (const sub of node.subFolders) {
      walk(sub, effective);
    }
  }

  walk(tree, false);
  return map;
}

/** Find a folder anywhere in the tree by its ID. */
export function findFolderById(tree: FolderTreeNode, folderId: number): FolderTreeNode | null {
  if (tree.id === folderId) return tree;
  for (const sub of tree.subFolders) {
    const found = findFolderById(sub, folderId);
    if (found) return found;
  }
  return null;
}

/** Find a loadout and its parent folder by loadout ID. */
export function findLoadoutInTree(
  tree: FolderTreeNode,
  loadoutId: number
): { folder: FolderTreeNode | null; loadout: { id: number; name: string } | null } {
  const loadout = tree.loadouts.find(l => l.id === loadoutId);
  if (loadout) return { folder: tree, loadout };
  for (const sub of tree.subFolders) {
    const result = findLoadoutInTree(sub, loadoutId);
    if (result.loadout) return result;
  }
  return { folder: null, loadout: null };
}
