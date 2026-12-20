/* Read-only Actions preflight. Not shipped or used as a lifecycle authority. */
#include <inttypes.h>
#include <libproc.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>
#include <sys/proc_info.h>
#include <sys/socketvar.h>
#include <netinet/in.h>
#include <netinet/in_pcb.h>
#include <netinet/tcp.h>
#include <netinet/tcp_timer.h>
#include <netinet/tcp_var.h>
#include <sys/stat.h>
#include <unistd.h>

int main(void) {
    struct proc_bsdinfo info;
    char path[PROC_PIDPATHINFO_MAXSIZE];
    memset(&info, 0, sizeof(info));
    int bytes = proc_pidinfo(getpid(), PROC_PIDTBSDINFO, 0, &info, sizeof(info));
    int path_bytes = proc_pidpath(getpid(), path, sizeof(path));
    if (bytes != (int)sizeof(info) || path_bytes <= 0 || info.pbi_pid != (uint32_t)getpid()) {
        fprintf(stderr, "Darwin self identity query failed bytes=%d pathBytes=%d\n", bytes, path_bytes);
        return 1;
    }
    struct stat file_info;
    if (lstat(path, &file_info) != 0 || !S_ISREG(file_info.st_mode)) {
        perror("Darwin self executable lstat failed");
        return 1;
    }
    /* Do not serialize arbitrary path text without JSON escaping. */
    printf("{\"pid\":%u,\"parentPid\":%u,\"startSeconds\":%" PRIu64
           ",\"startMicroseconds\":%" PRIu64 ",\"identityBytes\":%d,"
           "\"pathBytes\":%d,\"bsdInfoSize\":%zu,\"fdInfoSize\":%zu,"
           "\"socketFdInfoSize\":%zu,\"startSecondsOffset\":%zu,"
           "\"startMicrosecondsOffset\":%zu,\"pidOffset\":%zu,"
           "\"procPidBsdInfo\":%d,\"procPidListFds\":%d,\"procPidFdSocketInfo\":%d,"
           "\"tcpGenerationSize\":%zu,\"tcpPcb64Size\":%zu,\"tcpPcb64PortOffset\":%zu,\"tcpPcb64StateOffset\":%zu,"
           "\"socketFamilyOffset\":%zu,\"socketKindOffset\":%zu,\"tcpStateOffset\":%zu,\"localPortOffset\":%zu,"
           "\"statSize\":%zu,\"statModeOffset\":%zu,\"statFileSizeOffset\":%zu,"
           "\"executableMode\":%u,\"executableBytes\":%" PRId64 "}\n",
           info.pbi_pid, info.pbi_ppid, (uint64_t)info.pbi_start_tvsec,
           (uint64_t)info.pbi_start_tvusec, bytes, path_bytes,
           sizeof(struct proc_bsdinfo), sizeof(struct proc_fdinfo), sizeof(struct socket_fdinfo),
           offsetof(struct proc_bsdinfo, pbi_start_tvsec), offsetof(struct proc_bsdinfo, pbi_start_tvusec),
           offsetof(struct proc_bsdinfo, pbi_pid), PROC_PIDTBSDINFO, PROC_PIDLISTFDS, PROC_PIDFDSOCKETINFO,
           sizeof(struct xinpgen), sizeof(struct xtcpcb64), offsetof(struct xtcpcb64, xt_inpcb.inp_lport),
           offsetof(struct xtcpcb64, t_state),
           offsetof(struct socket_fdinfo, psi.soi_family), offsetof(struct socket_fdinfo, psi.soi_kind),
           offsetof(struct socket_fdinfo, psi.soi_proto.pri_tcp.tcpsi_state),
           offsetof(struct socket_fdinfo, psi.soi_proto.pri_tcp.tcpsi_ini.insi_lport),
           sizeof(struct stat), offsetof(struct stat, st_mode), offsetof(struct stat, st_size),
           (unsigned int)file_info.st_mode, (int64_t)file_info.st_size);
    return 0;
}
