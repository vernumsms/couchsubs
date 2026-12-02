import gzip,json,tempfile,unittest
from pathlib import Path
from unittest.mock import patch
import source_watch as sw

class SourceWatchTests(unittest.TestCase):
    def setUp(self):
        self.temp=tempfile.TemporaryDirectory();self.root=Path(self.temp.name)
        self.patch=patch.object(sw,'ROOT',self.root/'source-watch');self.patch.start();self.monitor=sw.Monitor()
    def tearDown(self):
        self.monitor.db.close();self.patch.stop();self.temp.cleanup()
    def test_existing_translation_cannot_be_replaced(self):
        en='Please open the heavy window.'
        self.monitor.db.execute('insert into baseline values(?,?)',(sw.key(en),'Şu ağır pencereyi açar mısın?'))
        self.monitor.observe('test-source','fixture',[(en,'Lütfen ağır pencereyi aç.')])
        self.assertEqual(self.monitor.db.execute('select state from candidates').fetchone()[0],'hold-existing')
        self.assertEqual(self.monitor.publish(),0)
    def test_conflicting_additions_are_held_and_not_published(self):
        en='Please open the heavy window.'
        self.monitor.observe('first','fixture',[(en,'Lütfen ağır pencereyi aç.')])
        self.monitor.observe('second','fixture',[(en,'Lütfen ağır kapıyı aç.')])
        self.assertEqual(set(r[0] for r in self.monitor.db.execute('select state from candidates')),{'hold-conflict'})
        self.assertEqual(self.monitor.publish(),0)
    def test_repeated_snapshot_does_not_duplicate_candidates(self):
        rows=[('Please open the heavy window.','Lütfen ağır pencereyi aç.')]
        self.monitor.observe('first','fixture',rows);self.monitor.observe('first','fixture',rows)
        self.assertEqual(self.monitor.db.execute('select count(*) from candidates').fetchone()[0],1)
    def test_later_conflict_withdraws_previously_screened_addition(self):
        en='Please open the heavy window.'
        self.monitor.observe('first','fixture',[(en,'Lütfen ağır pencereyi aç.')])
        self.monitor.db.execute("update candidates set state='screened-addition',score=0.9")
        self.assertEqual(self.monitor.publish(),1)
        self.monitor.observe('second','fixture',[(en,'Lütfen ağır kapıyı aç.')])
        self.assertEqual(self.monitor.publish(),0)
        self.assertEqual(set(r[0] for r in self.monitor.db.execute('select state from candidates')),{'hold-conflict'})
    def test_long_server_retry_after_is_respected(self):
        import urllib.error
        error=urllib.error.HTTPError('https://capiche.gg/config.js',429,'slow down',{'Retry-After':'172800'},None)
        self.assertEqual(sw.retry_delay(error),172800)
    def test_unrelated_download_host_is_rejected(self):
        with self.assertRaises(ValueError):sw.check_url('https://example.org/payload')
        with self.assertRaises(ValueError):sw.check_url('http://capiche.gg/config.js')
    def test_missing_character_or_negation_requires_review(self):
        self.assertIn('name-review',sw.risks('Lucia should open the heavy window.','Şu ağır pencereyi açmalısın.'))
        self.assertIn('context-review',sw.risks('You should not open the window.','Pencereyi açmalısın.'))
    def test_invalid_dictionary_is_not_decoded(self):
        with self.assertRaises(ValueError):list(sw.decode_gamecaption_ui(b'bad-format'))

    def test_existing_monitor_learns_reviewed_session_pack_and_holds_queued_conflict(self):
        english='Please wake up, Mr. Ye.';expected='Lütfen uyanın, Bay Ye.'
        self.monitor.observe('test-source','fixture',[(english,'Yanlış çeviri.')])
        self.monitor.db.execute("update candidates set state='screened-addition',score=0.9")
        self.monitor.db.execute("insert into meta values('seeded','old')")
        installed=self.root/'installed';packs=installed/'game-packs';packs.mkdir(parents=True)
        raw=gzip.compress(json.dumps({'format':2,'entries':{sw.key(english):expected}}).encode(),mtime=0)
        (packs/sw.SESSION_REVIEWED_PACK).write_bytes(raw)
        with patch.object(sw,'APP',installed),patch.object(sw,'SESSION_REVIEWED_SHA256',sw.digest(raw)):
            self.monitor.seed()
            self.monitor.seed()
        self.assertEqual(expected,self.monitor.db.execute('select turkish from baseline where key=?',(sw.key(english),)).fetchone()[0])
        self.assertEqual('hold-existing',self.monitor.db.execute('select state from candidates').fetchone()[0])
        self.assertEqual(0,self.monitor.publish())

    def test_session_overlay_waits_for_install_and_rejects_changed_pack_before_writing(self):
        installed=self.root/'installed';packs=installed/'game-packs';packs.mkdir(parents=True)
        with patch.object(sw,'APP',installed):
            self.monitor.seed_session_reviewed()
            self.assertEqual(0,self.monitor.db.execute('select count(*) from baseline').fetchone()[0])
            (packs/sw.SESSION_REVIEWED_PACK).write_bytes(b'unreviewed')
            with self.assertRaisesRegex(ValueError,'hash mismatch'):self.monitor.seed_session_reviewed()
            self.assertEqual(0,self.monitor.db.execute('select count(*) from baseline').fetchone()[0])

    def test_corrected_session_pack_removes_only_its_own_bad_v7_thank_you_binding(self):
        installed=self.root/'installed';packs=installed/'game-packs';packs.mkdir(parents=True)
        raw=gzip.compress(json.dumps({'format':2,'entries':{sw.key('Mr. Ye? Please wake up.'):'Bay Ye? Lütfen uyanın.'}}).encode(),mtime=0)
        (packs/sw.SESSION_REVIEWED_PACK).write_bytes(raw)
        for old,expected in [('Bay Ye? Lütfen uyanın.',None),('Teşekkürler.','Teşekkürler.')]:
            self.monitor.db.execute('insert or replace into baseline values(?,?)',(sw.key('Thanoou!'),old))
            self.monitor.db.execute("insert or replace into meta values('session-reviewed-sha256','d0c915e51f7a8146942b4bc0ada69cbc67accffd31952627c801374341416dde')")
            with patch.object(sw,'APP',installed),patch.object(sw,'SESSION_REVIEWED_SHA256',sw.digest(raw)):
                self.monitor.seed_session_reviewed()
            row=self.monitor.db.execute('select turkish from baseline where key=?',(sw.key('Thanoou!'),)).fetchone()
            self.assertEqual(expected,row[0] if row else None)

    def test_daily_checks_survive_restart_and_do_not_repeat_between_deadlines(self):
        with patch.object(sw.time,'time',return_value=1000) as clock, \
             patch.object(sw.Monitor,'status'), \
             patch.object(sw.Monitor,'console',autospec=True,side_effect=lambda m:m.source('console-translator','v1','checked')) as console, \
             patch.object(sw.Monitor,'gamecaption',autospec=True,side_effect=lambda m:m.source('game-caption','v1','checked')) as caption, \
             patch.object(sw.Monitor,'capiche',autospec=True,side_effect=lambda m:m.source('capiche','v1','checked')) as capiche:
            self.monitor.cycle()
            self.monitor.cycle()
            self.monitor.db.close();self.monitor=sw.Monitor()
            clock.return_value=1000+86400-1
            self.monitor.cycle()
            self.assertEqual([1,1,1],[console.call_count,caption.call_count,capiche.call_count])
            clock.return_value=1000+86400
            self.monitor.cycle()
            self.assertEqual([2,2,2],[console.call_count,caption.call_count,capiche.call_count])
            clock.return_value=1000+10*86400
            self.monitor.cycle()
            self.assertEqual([3,3,3],[console.call_count,caption.call_count,capiche.call_count])

    def test_denied_public_source_is_reported_and_not_retried_each_minute(self):
        error=sw.urllib.error.HTTPError('https://capiche.gg/config.js',403,'Forbidden',{},None)
        with patch.object(sw.time,'time',return_value=1000) as clock,patch.object(self.monitor,'status'), \
             patch.object(self.monitor,'console'),patch.object(self.monitor,'gamecaption'), \
             patch.object(self.monitor,'capiche',side_effect=error) as capiche:
            self.monitor.cycle()
            state,next_check=self.monitor.db.execute("select status,next from sources where id='capiche'").fetchone()
            self.assertEqual(('access-required',87400),(state,next_check))
            clock.return_value=1060
            self.monitor.cycle()
            self.assertEqual(1,capiche.call_count)

    def test_status_separates_daily_remote_check_from_current_local_audio_progress(self):
        fixture=self.root/'capiche';fixture.mkdir()
        (fixture/'download-progress.json').write_text(json.dumps({'stage':'stopped','clips':28035,'error':'403 revoked','updatedAt':'download-time'}))
        (fixture/'install-progress.json').write_text(json.dumps({'totalAvailable':28409,'active':27414,'heldOrPending':621,'updatedAt':'import-time'}))
        self.monitor.source('capiche','old-client','current-pipeline',{'downloaded':7398,'screenedActive':7305,'downloadStage':'server-requested-wait'})
        checked=self.monitor.db.execute("select checked from sources where id='capiche'").fetchone()[0]
        with patch.object(sw,'CAPICHE',fixture):self.monitor.status()
        report=sw.read(sw.ROOT/'status.json');source=report['sources'][0]
        self.assertEqual(24,report['intervalHours'])
        self.assertEqual(checked,source['checkedAt'])
        self.assertNotIn('downloaded',source['detail'])
        self.assertTrue(source['scheduledDaily'])
        self.assertIsNotNone(source['nextCheckAt'])
        self.assertEqual('access-revoked',report['localDubbing']['state'])
        self.assertEqual(374,report['localDubbing']['remaining'])
        self.assertEqual(27414,report['localDubbing']['screenedActive'])
        self.assertFalse(report['localDubbing']['remoteAudioCatalogVerified'])
        self.assertFalse(report['localDubbing']['automaticAudioDownload'])

    def test_unavailable_local_audio_status_does_not_claim_remote_access(self):
        with patch.object(sw,'CAPICHE',self.root/'missing'):
            status=sw.local_dubbing_status()
        self.assertEqual('local-progress-unavailable',status['state'])
        self.assertFalse(status['automaticAudioDownload'])

if __name__=='__main__':unittest.main()
