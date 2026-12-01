# Managed by Ansible (infra/ansible/roles/k3s). containerd's default profile for
# Kubernetes pods, plus rules for the stacked label.
#
# Why: on AppArmor 5 (Ubuntu 26.04) pod processes carry the label
# "cri-containerd.apparmor.d//&unconfined". containerd's built-in profile only
# allows signals/ptrace between peers named exactly "cri-containerd.apparmor.d",
# so processes in the same container could not signal each other (Postgres
# could not wake its checkpointer, gosu hung). containerd uses an already-loaded
# profile of this name instead of generating its own, and /etc/apparmor.d is
# loaded at boot before k3s starts.
#include <tunables/global>

profile cri-containerd.apparmor.d flags=(attach_disconnected,mediate_deleted) {
  #include <abstractions/base>

  network,
  capability,
  file,
  umount,

  # Host processes, the OCI runtime and the manager may signal container processes.
  signal (receive) peer=unconfined,
  signal (receive) peer=runc,
  signal (receive) peer=crun,
  # Container processes may signal each other. The glob also matches the
  # stacked "cri-containerd.apparmor.d//&unconfined" label (the actual fix).
  signal (send,receive) peer=cri-containerd.apparmor.d**,

  deny @{PROC}/* w,
  deny @{PROC}/{[^1-9],[^1-9][^0-9],[^1-9s][^0-9y][^0-9s],[^1-9][^0-9][^0-9][^0-9/]*}/** w,
  deny @{PROC}/sys/[^k]** w,
  deny @{PROC}/sys/kernel/{?,??,[^s][^h][^m]**} w,
  deny @{PROC}/sysrq-trigger rwklx,
  deny @{PROC}/kcore rwklx,

  deny mount,

  deny /sys/[^f]*/** wklx,
  deny /sys/f[^s]*/** wklx,
  deny /sys/fs/[^c]*/** wklx,
  deny /sys/fs/c[^g]*/** wklx,
  deny /sys/fs/cg[^r]*/** wklx,
  deny /sys/firmware/** rwklx,
  deny /sys/devices/virtual/powercap/** rwklx,
  deny /sys/kernel/security/** rwklx,

  # Processes in a container may trace each other, if Yama allows it.
  ptrace (trace,tracedby,read,readby) peer=cri-containerd.apparmor.d**,
}
