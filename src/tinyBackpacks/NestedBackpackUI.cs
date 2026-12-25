using System.Collections.Generic;
using Photon.Pun;
using UnityEngine;
using UnityEngine.UI;

namespace tinyBackpacks
{
	/// <summary>
	/// Shows the backpack UI of a backpack that is nested inside another backpack, rendered
	/// on top of that nested backpack's slice in the backpack wheel (the inventory UI).
	///
	/// How it works:
	///  - When the player opens a backpack that contains another backpack, this clones the
	///    game's own BackpackWheel and initialises the clone with the INNER backpack's
	///    reference, so the clone is a real, fully working wheel of the inner contents.
	///  - The clone is parented next to the original wheel and forced to the top sibling.
	///    It is scaled down (each nesting level is smaller than the UI one level above it)
	///    and pushed radially outward from its host cell so its element arc sits outside
	///    the slot area instead of on top of it. The clone's item elements are laid out
	///    along a wide arc (135 degrees) that curves around the host cell into the screen
	///    corner that cell sits in — a top-right cell gets its elements in the top-right
	///    quarter of the circle around it, and so on for every corner. Only the icons are
	///    raycast targets, so an inner element is selected only when actually hovered.
	///    The clone's own "pick up / wear"
	///    slice (slices[0]) is hidden — picking the nested backpack up is handled by
	///    clicking the backpack element in the parent wheel.
	///  - Because the clone is a genuine BackpackWheel, hovering its slices shows the game's
	///    native "Take: X" text and releasing the interact key takes the hovered item out of
	///    the inner backpack through the game's native take-out path (Item.Interact ->
	///    RequestPickup -> master), which also keeps the data in sync.
	///  - A backpack nested even deeper gets its own clone wheel on top of its slice, and so
	///    on recursively (bounded by MaxCloneDepth). Drilling into a nested backpack (selecting
	///    it) re-points the original wheel at the inner backpack; the clones are rebuilt for the
	///    new contents automatically.
	///
	/// No reflection is used — every game member accessed here is public (the project builds
	/// with the publicizer enabled).
	/// </summary>
	public class NestedBackpackUI : MonoBehaviour
	{
		// Each nesting level shrinks the nested UI by this factor relative to the UI one
		// level above it, so the first nested level is smaller than the main backpack
		// wheel. Shrink history: 0.55 -> 0.275 -> 0.15 -> 0.10. MinScale is the floor
		// for deeper levels: a backpack nested inside a backpack (two levels down and
		// beyond) would otherwise shrink to 0.01 and become unreadable, so those are
		// held at this size instead — the player asked for backpacks-in-backpacks to be
		// bigger.
		private const float LevelShrink = 0.10f;
		private const float MinScale = 0.10f;

		// Shared alpha-blending UI material used to make empty nested slots invisible
		// while keeping their rect raycast-visible (the game's own UI material ignores
		// vertex alpha, so a cleared colour alone still drew a solid square). Created
		// lazily from "UI/Default", present in any build that uses Unity UI.
		private static Material? s_clearUiMaterial;

		private static Material? GetClearUiMaterial()
		{
			if (s_clearUiMaterial == null)
			{
				Shader? uiShader = Shader.Find("UI/Default");
				if (uiShader != null)
				{
					s_clearUiMaterial = new Material(uiShader);
				}
			}
			return s_clearUiMaterial;
		}

		// The nested UI's elements are laid out along a wide arc (135 degrees)
		// centred on the direction of the host cell from its wheel's centre — i.e. the
		// elements fan out toward the screen corner the nested backpack's cell sits in
		// (a top-right cell gets its elements in the top-right, and so on). The span is
		// wider than a quarter circle so the elements stay clearly separated and easy
		// to hover individually at the small nested scale.
		private const float ArcSpanDegrees = 135f;

		// How far (as a fraction of the host cell's distance from the root wheel's
		// centre) each clone is pushed radially outward along its corner direction, so
		// its element arc sits OUTSIDE the slot/element area it originates from instead
		// of being centred on top of the backpack slot.
		private const float OutwardPush = 0.35f;

		// How many levels of nested backpacks to render simultaneously. A backpack nested
		// inside another backpack (recursively) gets its own clone wheel, up to this depth.
		private const int MaxCloneDepth = 3;

		private sealed class CloneEntry
		{
			// Always assigned a live GameObject/BackpackWheel when the entry is created; a
			// null-forgiving default just satisfies the nullable analyzer.
			public GameObject Root = null!;
			public BackpackWheel Wheel = null!;
			public int NestedViewId;      // PhotonView ViewID of the nested backpack item.
			public int HostInstanceId;    // InstanceID of the wheel that hosts the nested slice.
			public int HostSliceIndex;   // Slice index within the host wheel (slot + 1).
			public int Depth = 0;

			// The uniform scale applied to this clone's root; recorded so a deeper clone
			// can derive its own size relative to the UI one level above it.
			public float Scale = 1f;
		}

		private readonly Dictionary<int, CloneEntry> _clones = new Dictionary<int, CloneEntry>();
		private int _lastHostViewId = -1;

		private void Update()
		{
			GUIManager? instance = GUIManager.instance;
			Character? localCharacter = Character.localCharacter;
			BackpackWheel? wheel = instance != null ? instance.backpackWheel : null;

			if (wheel == null
				|| localCharacter == null
				|| localCharacter.data == null
				|| !localCharacter.data.usingBackpackWheel
				|| !wheel.gameObject.activeInHierarchy
				|| !wheel.backpack.exists)
			{
				DestroyAllClones();
				_lastHostViewId = -1;
				return;
			}

			// If the wheel now points at a different backpack (drilled into a nested one, or a
			// different backpack was opened), drop the stale clones — they get rebuilt below.
			PhotonView? hostView = wheel.backpack.view;
			int hostViewId = hostView != null ? hostView.ViewID : 0;
			if (hostViewId != _lastHostViewId)
			{
				DestroyAllClones();
				_lastHostViewId = hostViewId;
			}

			// Scan the open wheel and every live clone for nested backpacks, creating a clone
			// wheel for each one found.
			ScanWheel(wheel, wheel.gameObject.GetInstanceID(), 0);
			CloneEntry[] snapshot = new CloneEntry[_clones.Count];
			_clones.Values.CopyTo(snapshot, 0);
			foreach (CloneEntry entry in snapshot)
			{
				if (entry.Depth < MaxCloneDepth
					&& entry.Root != null
					&& entry.Wheel != null
					&& entry.Wheel.backpack.exists)
				{
					ScanWheel(entry.Wheel, entry.Root.GetInstanceID(), entry.Depth + 1);
				}
			}

			// Position each clone on its host cell's corner arc and drop any that went
			// stale.
			snapshot = new CloneEntry[_clones.Count];
			_clones.Values.CopyTo(snapshot, 0);
			foreach (CloneEntry entry in snapshot)
			{
				if (entry.Root == null || entry.Wheel == null || !entry.Wheel.backpack.exists)
				{
					RemoveClone(entry.NestedViewId);
					continue;
				}
				PositionClone(entry);
			}
		}

		private void ScanWheel(BackpackWheel wheel, int hostInstanceId, int depth)
		{
			BackpackData? data = wheel.backpack.GetData();
			if (data == null)
			{
				return;
			}

			ItemSlot[]? slots = data.itemSlots;
			if (slots == null)
			{
				return;
			}

			BackpackVisuals? visuals = wheel.backpack.GetVisuals();
			if (visuals == null)
			{
				return;
			}

			int maxSlice = wheel.slices.Length - 1;
			for (int i = 0; i < slots.Length && i < maxSlice; i++)
			{
				ItemSlot? slot = slots[i];
				if (slot == null || slot.IsEmpty() || slot.prefab == null)
				{
					continue;
				}
				if (slot.prefab.GetComponent<Backpack>() == null)
				{
					continue; // not a backpack — nothing to nest
				}

				Item? nestedItem;
				if (!visuals.TryGetSpawnedItem((byte)i, out nestedItem) || nestedItem == null)
				{
					continue; // the nested visual has not spawned on this client yet
				}
				if (nestedItem.GetComponent<ItemBackpackVisuals>() == null)
				{
					continue; // cannot build a wheel over it
				}

				PhotonView? nestedView = nestedItem.GetComponent<PhotonView>();
				if (nestedView == null)
				{
					continue;
				}

				int nestedViewId = nestedView.ViewID;
				_clones.TryGetValue(nestedViewId, out CloneEntry existing);
				if (existing == null || existing.Root == null || existing.Wheel == null)
				{
					CloneEntry? created = CreateClone(i + 1, nestedItem, nestedViewId, hostInstanceId, depth);
					if (created != null)
					{
						_clones[nestedViewId] = created;
					}
					continue;
				}
				existing.HostInstanceId = hostInstanceId;
				existing.HostSliceIndex = i + 1;
				existing.Depth = depth;
			}
		}

		private CloneEntry? CreateClone(int hostSliceIndex, Item nestedItem, int nestedViewId, int hostInstanceId, int depth)
		{
			GUIManager? instance = GUIManager.instance;
			BackpackWheel? original = instance != null ? instance.backpackWheel : null;
			if (original == null)
			{
				return null;
			}

			// Clone the wheel prefab from the original so the clone lives in the same canvas /
			// container and inherits the exact slice layout, then force it to the top.
			Transform? parent = original.transform.parent;
			GameObject cloneObj = parent != null
				? Instantiate(original.gameObject, parent)
				: Instantiate(original.gameObject);
			if (cloneObj == null)
			{
				return null;
			}
			cloneObj.transform.SetAsLastSibling();

			BackpackWheel? cloneWheel = cloneObj.GetComponent<BackpackWheel>();
			if (cloneWheel == null)
			{
				Destroy(cloneObj);
				return null;
			}

			BackpackReference innerRef = BackpackReference.GetFromBackpackItem(nestedItem);
			if (!innerRef.exists || innerRef.GetData() == null)
			{
				Destroy(cloneObj);
				return null;
			}

			Backpack? nestedBackpack = nestedItem as Backpack;
			int slotCount = nestedBackpack != null ? nestedBackpack.slotCount : 4;
			BackpackSlot.BackpackType backpackType = nestedBackpack != null
				? nestedBackpack.backpackType
				: BackpackSlot.BackpackType.Backpack;

			int safeSlotCount = slotCount;
			if (safeSlotCount > cloneWheel.slices.Length - 1)
			{
				safeSlotCount = cloneWheel.slices.Length - 1;
			}
			if (safeSlotCount < 0)
			{
				safeSlotCount = 0;
			}

			// InitWheel rewires the clone's own slices to the clone and activates the wheel.
			cloneWheel.InitWheel(innerRef, safeSlotCount, backpackType);

			// InitWheel mirrors the player's held item into the clone's centre
			// (currentlyHeldItem) whenever they are holding something. The main wheel
			// already shows the held item in its own centre, so the clone showing it too
			// just duplicated the icon over the nested backpack's cell — hide it.
			if (cloneWheel.currentlyHeldItem != null)
			{
				cloneWheel.currentlyHeldItem.enabled = false;
			}

			// Drop the nested backpack's own "pick up / wear" slice (slices[0], the
			// InitPickupBackpack one). Picking the nested backpack up is handled by clicking
			// the backpack element in the parent wheel (covered by another mod), so the
			// nested UI must not show a pickup slice for it.
			BackpackWheelSlice[] cloneSlices = cloneWheel.slices;
			if (cloneSlices != null && cloneSlices.Length > 0 && cloneSlices[0] != null)
			{
				cloneSlices[0].gameObject.SetActive(false);
			}

			// Hover gating: every game slice also carries a huge 3000x3000 sector image
			// (its "Mask" child) with raycast enabled. On the clone that huge invisible
			// area captures the cursor well beyond the visible elements, so a slice gets
			// selected without the player actually pointing at one, and stays selected
			// until the cursor moves far away. Keep only each slice's icon as a raycast
			// target, so an inner element is selected only when the cursor is really
			// over it.
			if (cloneSlices != null)
			{
				foreach (Graphic graphic in cloneObj.GetComponentsInChildren<Graphic>(true))
				{
					graphic.raycastTarget = false;
				}
				for (int s = 0; s < cloneSlices.Length; s++)
				{
					BackpackWheelSlice? slice = cloneSlices[s];
					if (slice == null || slice.image == null)
					{
						continue;
					}
					slice.image.raycastTarget = true;
					// An empty slot's icon image is DISABLED by SetItemIcon(null), which
					// leaves it with no raycast target — so it could never be hovered and
					// stashing into the nested backpack was impossible (only taking worked,
					// since filled slots keep a live icon). Re-enable the image so the empty
					// slot still captures the pointer and the game's native stash path can
					// run, then make it draw NOTHING so it looks empty like vanilla: for an
					// Item-type reference SharedInit stamps the backpack prefab's icon onto
					// every slice and SetItemIcon(null) only disables the image without
					// clearing the texture (a ghost icon showed through). Nulling the texture
					// and clearing the colour alone still drew a solid square (white, then
					// black) because the game's UI material ignores vertex alpha, so swap in
					// a real alpha-blending material (UI/Default): with colour = clear the
					// image renders nothing while its rect still captures the pointer.
					if (!slice.image.enabled)
					{
						slice.image.enabled = true;
						slice.image.texture = null;
						slice.image.color = Color.clear;
						Material? clearMat = GetClearUiMaterial();
						if (clearMat != null)
						{
							slice.image.material = clearMat;
						}
					}
				}
			}

			return new CloneEntry
			{
				Root = cloneObj,
				Wheel = cloneWheel,
				NestedViewId = nestedViewId,
				HostInstanceId = hostInstanceId,
				HostSliceIndex = hostSliceIndex,
				Depth = depth,
				Scale = Mathf.Clamp(Mathf.Pow(LevelShrink, depth), MinScale, 1f)
			};
		}

		private void PositionClone(CloneEntry entry)
		{
			BackpackWheel? hostWheel = FindWheel(entry.HostInstanceId);
			if (hostWheel == null || entry.HostSliceIndex < 0 || entry.HostSliceIndex >= hostWheel.slices.Length)
			{
				RemoveClone(entry.NestedViewId);
				return;
			}

			RectTransform? cloneRt = entry.Root.GetComponent<RectTransform>();
			RectTransform? hostRt = hostWheel.transform as RectTransform;
			if (cloneRt == null || hostRt == null)
			{
				return;
			}

			// The host cell's visual position is the nested backpack's ICON, not the segment
			// transform: every wheel segment is a concentric 900x900 square at the wheel's
			// centre, only rotated, so segment positions carry no corner information.
			UIWheelSlice? hostSlice = hostWheel.slices[entry.HostSliceIndex];
			BackpackWheelSlice? hostItemSlice = hostSlice as BackpackWheelSlice;
			RectTransform? hostIconRt = hostItemSlice != null && hostItemSlice.image != null
				? hostItemSlice.image.rectTransform as RectTransform
				: null;
			RectTransform? hostSliceRt = hostSlice != null ? hostSlice.transform as RectTransform : null;

			// The arc's fan direction is anchored to the ROOT wheel's centre (the main
			// backpack wheel), not the immediate host's centre: a deeper clone's arc
			// must expand outward toward the screen corner/edge, never fold back
			// inward over the slot it is hosted in. For a depth-1 clone the root wheel
			// IS the host wheel, so its behaviour is unchanged.
			RectTransform? centreRt = hostRt;
			BackpackWheel? rootWheel = GUIManager.instance != null ? GUIManager.instance.backpackWheel : null;
			if (rootWheel != null)
			{
				RectTransform? rootRt = rootWheel.transform as RectTransform;
				if (rootRt != null)
				{
					centreRt = rootRt;
				}
			}
			Vector3 hostCentre = centreRt.position;
			Vector3 cellPos = hostIconRt != null
				? hostIconRt.position
				: hostSliceRt != null ? hostSliceRt.position : hostCentre;

			// Corner direction: from the host wheel's centre toward the host cell. A
			// top-right cell yields the top-right direction, and so on for every cell.
			Vector3 cornerDir = cellPos - hostCentre;
			if (cornerDir.sqrMagnitude < 0.0001f)
			{
				cornerDir = Vector3.up;
			}
			cornerDir.Normalize();

			float cornerAngle = Mathf.Atan2(cornerDir.y, cornerDir.x) * Mathf.Rad2Deg;

			// Scale: this clone is LevelShrink times smaller than the UI one level above
			// it (the main wheel is depth 0), so every level is strictly smaller than the
			// previous one.
			float scale = Mathf.Clamp(Mathf.Pow(LevelShrink, entry.Depth), MinScale, 1f);
			entry.Scale = scale;

			// Normalize to center anchor/pivot so the clone's `position` becomes its
			// visual center. The clone is NOT centred on the host cell: it is pushed
			// radially outward along the corner direction (away from the root wheel's
			// centre) so its element arc sits OUTSIDE the slot/element area it comes
			// from, instead of overlapping the backpack slot it is hosted in. The fan
			// still points toward the screen corner.
			cloneRt.anchorMin = new Vector2(0.5f, 0.5f);
			cloneRt.anchorMax = new Vector2(0.5f, 0.5f);
			cloneRt.pivot = new Vector2(0.5f, 0.5f);
			float cellDist = (cellPos - hostCentre).magnitude;
			cloneRt.position = cellPos + cornerDir * (OutwardPush * cellDist);
			cloneRt.localScale = Vector3.one * scale;

			// Lay the clone's item elements out along a wide arc that curves around the
			// host cell into the corner: N elements spread evenly across
			// ArcSpanDegrees (135) centred on cornerAngle. Each element's whole slice is
			// rotated instead of moving just its icon: a slice's icon is clipped by that
			// slice's wedge-shaped mask, so rotating the slice carries the wedge and the
			// icon together and the icon stays visible at its new angle. The icon is then
			// counter-rotated to stay screen-upright, exactly like the game's own wheel.
			BackpackWheelSlice[] cloneSlices = entry.Wheel.slices;
			int elementCount = 0;
			for (int s = 1; s < cloneSlices.Length; s++)
			{
				if (cloneSlices[s] != null && cloneSlices[s].gameObject.activeInHierarchy)
				{
					elementCount++;
				}
			}

			float stepDegrees = elementCount > 1 ? ArcSpanDegrees / (elementCount - 1) : 0f;
			int element = 0;
			for (int s = 1; s < cloneSlices.Length; s++)
			{
				BackpackWheelSlice? slice = cloneSlices[s];
				if (slice == null || !slice.gameObject.activeInHierarchy)
				{
					continue;
				}

				element++; // arc positions are assigned by active-slice order, stable per frame

				RectTransform? sliceRt = slice.transform as RectTransform;
				RectTransform? iconRt = slice.image != null ? slice.image.rectTransform as RectTransform : null;
				if (sliceRt == null || iconRt == null)
				{
					continue;
				}

				// The icon's authored offset inside its slice determines the slice's
				// authored angle. This offset is never modified by this layout, so
				// re-reading it on later frames stays stable. Its parent (the "Segment"
				// node) may carry its own rotation, which is included here.
				RectTransform? segRt = iconRt.parent as RectTransform;
				float segAngle = segRt != null ? ZAngle(segRt.localRotation) : 0f;
				Vector2 iconOffset = iconRt.anchoredPosition;
				float authoredAngle = iconOffset.sqrMagnitude > 0.0001f
					? Mathf.Atan2(iconOffset.y, iconOffset.x) * Mathf.Rad2Deg
					: 90f;

				RectTransform? wheelRt = sliceRt.parent as RectTransform;
				float wheelAngle = wheelRt != null ? ZAngle(wheelRt.localRotation) : 0f;

				float targetAngle = cornerAngle + (element - 1 - (elementCount - 1) * 0.5f) * stepDegrees;

				// Rotate the slice so its icon lands on targetAngle, then counter-rotate
				// the icon so its world rotation stays zero (screen-upright).
				float sliceAngle = targetAngle - wheelAngle - segAngle - authoredAngle;
				sliceRt.localRotation = Quaternion.Euler(0f, 0f, sliceAngle);
				iconRt.localRotation = Quaternion.Euler(0f, 0f, -(wheelAngle + sliceAngle + segAngle));
			}
		}

		// Z rotation in degrees of a quaternion that only rotates around Z — which is all
		// the wheel UI ever uses.
		private static float ZAngle(Quaternion q)
		{
			return 2f * Mathf.Atan2(q.z, q.w) * Mathf.Rad2Deg;
		}

		private BackpackWheel? FindWheel(int instanceId)
		{
			GUIManager? instance = GUIManager.instance;
			BackpackWheel? original = instance != null ? instance.backpackWheel : null;
			if (original != null && original.gameObject.GetInstanceID() == instanceId)
			{
				return original;
			}
			foreach (CloneEntry entry in _clones.Values)
			{
				if (entry.Root != null && entry.Root.GetInstanceID() == instanceId)
				{
					return entry.Wheel;
				}
			}
			return null;
		}

		private void RemoveClone(int nestedViewId)
		{
			CloneEntry? entry;
			if (_clones.TryGetValue(nestedViewId, out entry) && entry != null)
			{
				if (entry.Root != null)
				{
					Destroy(entry.Root);
				}
				_clones.Remove(nestedViewId);
			}
		}

		private void DestroyAllClones()
		{
			foreach (CloneEntry entry in _clones.Values)
			{
				if (entry.Root != null)
				{
					Destroy(entry.Root);
				}
			}
			_clones.Clear();
		}
	}
}