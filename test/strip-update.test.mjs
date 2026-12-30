/**
 * A stale update manifest must never replace a newer local strip.
 *
 *   node test/strip-update.test.mjs
 */

import assert from 'node:assert/strict'
import { stripUpdatePlan } from '../index.js'

const plan = (input) => stripUpdatePlan(input)

assert.equal(plan({
  runningVersion: '0.3.7',
  localVersion: '0.3.9',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'replace-with-local')

assert.equal(plan({
  runningVersion: '0.3.8',
  localVersion: '0.3.9',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'replace-with-local')

assert.equal(plan({
  runningVersion: '0.3.9',
  localVersion: '0.3.8',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'keep-running')

assert.equal(plan({
  localVersion: '0.3.9',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'start-local')

assert.equal(plan({
  runningVersion: '0.3.7',
  localVersion: '0.3.7',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'download-remote')

assert.equal(plan({
  runningVersion: '0.3.8',
  localVersion: '0.3.7',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'keep-running')

assert.equal(plan({
  localExists: false,
  remoteVersion: '0.3.8',
}), 'download-remote')

assert.equal(plan({
  runningVersion: '0.3.8',
  localVersion: '',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'keep-running')

assert.equal(plan({
  localVersion: '',
  localExists: true,
  remoteVersion: '0.3.8',
}), 'start-local')

console.log('ok - a stale manifest cannot downgrade a newer local strip')
